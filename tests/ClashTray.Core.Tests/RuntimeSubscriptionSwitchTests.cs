using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed partial class RuntimeSubscriptionSwitchTests
{
    [TestMethod]
    [DataRow("refresh")]
    [DataRow("reimport")]
    [DataRow("edit")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Runtime owns and disposes the injected file-lease source; it deterministically verifies cleanup ordering.")]
    public async Task SubscriptionSuccessIsPublishedOnlyAfterSwitchCompletes(string operation)
    {
        string root = TestFixtureDirectory.Create();
        Console.WriteLine($"Fixture lifetime root: {root}");
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        byte[] body = "port: 17890\nsocks-port: 17891\nmode: rule\nlog-level: info\n"u8.ToArray();
        using LoopbackSubscriptionServer server = new(body);
        Uri subscriptionUri = new($"http://127.0.0.1:{server.Port}/subscription.yaml");
        ConfigurationStore setupStore = new(paths);
        ConfigurationProfile imported = await setupStore.ImportSubscriptionAsync(subscriptionUri, "sub");
        TestSettingsStore settings = new TestSettingsStore(new AppSettings(ActiveConfigurationId: imported.Id));
        Directory.CreateDirectory(root);
        await File.AppendAllTextAsync(imported.Path, "# force a content change\n");
        byte[] previousContent = await File.ReadAllBytesAsync(imported.Path);
        DisposalFileLeaseSource fileLease = new(Path.Combine(root, "candidate-lifetime.tmp"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths, null, null, settings, null, new FailOnSecondValidation(), networkContextSource: fileLease);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            List<SubscriptionState> transitions = new();
            object gate = new();
            runtime.SnapshotChanged += (_, snapshot) =>
            {
                lock (gate)
                {
                    if (transitions.Count == 0 || transitions[^1] != snapshot.Subscription)
                    {
                        transitions.Add(snapshot.Subscription);
                    }
                }
            };

            await runtime.InitializeAsync();
            Assert.AreEqual(imported.Id, runtime.Settings.ActiveConfigurationId);
            Assert.IsTrue(runtime.Snapshot.Configurations.Single(configuration => configuration.Id == imported.Id).IsActive);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => operation switch
            {
                "reimport" => runtime.ImportSubscriptionAsync(subscriptionUri, "replacement"),
                "edit" => runtime.UpdateSubscriptionAsync(imported, "replacement", new Uri(subscriptionUri, "other.yaml"), 6),
                _ => runtime.RefreshSubscriptionAsync(imported with { IsActive = true })
            });
            CollectionAssert.AreEqual(previousContent, await File.ReadAllBytesAsync(imported.Path));
            Assert.AreEqual(imported, (await setupStore.ListAsync()).Single());

            lock (gate)
            {
                CollectionAssert.Contains(transitions, SubscriptionState.Applying);
                CollectionAssert.Contains(transitions, SubscriptionState.Failed);
                Assert.IsFalse(
                    transitions.Contains(SubscriptionState.Succeeded),
                    "Succeeded must not be published before the configuration switch commits.");
            }
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    private sealed class FailOnSecondValidation : IConfigurationCandidateValidator
    {
        private int _count;

        public Task ValidateAsync(string candidatePath, CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref _count) >= 2
                ? Task.FromException(new InvalidDataException("candidate rejected during switch"))
                : Task.CompletedTask;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubscriptionRollbackRestoresContentBeforeRestartOrCleanup(bool wasRunning)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new(paths);
            string source = Path.Combine(root, "rules.yml");
            const string previousYaml = "rules: ['MATCH,DIRECT']\n";
            await File.WriteAllTextAsync(source, previousYaml);
            ConfigurationProfile profile = await store.ImportLocalAsync(source);
            Guid backupId = Guid.NewGuid();
            await store.SavePersistentBackupAsync(backupId, profile, await store.CaptureBackupAsync(profile));
            await File.WriteAllTextAsync(profile.Path, "rules: []\n");

            ConfigurationSwitchRequest request = ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.SubscriptionRefresh, profile.Id);
            ConfigurationSwitchRuntimeState previous = new(profile.Id, wasRunning, false, SystemProxyState.Off, false, TunState.Off, 0);
            ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(request.OperationId, request.Source,
                profile.Id, profile.Id, wasRunning, false, SystemProxyState.Off, false, TunState.Off, 0).WithContentBackup(backupId);
            ConfigurationSwitchContext context = new(request, profile, previous, journal, (_, _) => Task.CompletedTask);
            string? restartedWith = null;
            ConfigurationSwitchEffects effects = new(
                (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask,
                async (_, token) => { restartedWith = await File.ReadAllTextAsync(profile.Path, token); },
                (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask,
                () => true, () => { });
            using OperationGate gate = new();
            using OperationGate.Lease lease = await gate.AcquireAsync();
            ConfigurationSwitchOperations operations = new(lease, store, () => new AppSettings(), _ => Task.FromResult(previous), effects);

            await operations.RollbackAsync(context, new InvalidOperationException("apply failed"), CancellationToken.None);
            Assert.AreEqual(previousYaml, await File.ReadAllTextAsync(profile.Path));
            Assert.AreEqual(wasRunning ? previousYaml : null, restartedWith);
        });
    }

    private sealed class DisposalFileLeaseSource(string path) : INetworkContextSource
    {
        private readonly FileStream _lease = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        public event EventHandler<NetworkContextSnapshot>? ContextChanged { add { } remove { } }
        public Task<NetworkContextSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new NetworkContextSnapshot(0, DateTimeOffset.UtcNow, NetworkConnectivityKind.None, null, null, NetworkPermissionState.Unavailable, false, false));
        public ValueTask DisposeAsync() => _lease.DisposeAsync();
    }
}
