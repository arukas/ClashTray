using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using ClashTray.Testing;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeSubscriptionSwitchTests
{
    private static readonly string[] SelectionThenClose = ["select", "close"];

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

    [TestMethod]
    public async Task SwitchingProxyOptionDisconnectsOnlyAfterSuccessfulSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using ProxySwitchHandler handler = new ProxySwitchHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.UpdateSettingsAsync(new AppSettingsPatch(DisconnectConnectionsAfterProxySwitch: SettingPatchValue.Set(true)));
            runtime.AttachControllerForTesting(api, usingServiceCore: false);
            await runtime.RefreshControllerDataForTestingAsync();

            await runtime.SelectProxyAsync("Auto", "new");

            CollectionAssert.AreEqual(SelectionThenClose, handler.Operations.Take(2).ToArray());
            Assert.AreEqual("new", runtime.Snapshot.ProxyGroups.Single(group => group.Name == "Auto").Current);
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [DataRow("old", false)]
    [DataRow("old", true)]
    [DataRow("other", false)]
    [DataRow("other", true)]
    public async Task UnconfirmedNodeSelectionNeverDisconnectsConnections(string observed, bool disconnect)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        using ProxySwitchHandler handler = new() { SelectedAfterWrite = observed };
        using HttpClient client = new(handler);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        await runtime.UpdateSettingsAsync(new AppSettingsPatch(DisconnectConnectionsAfterProxySwitch: SettingPatchValue.Set(disconnect)));
        runtime.AttachControllerForTesting(new MihomoApiClient(client, new Uri("http://127.0.0.1:9090"), ""), false);
        await runtime.RefreshControllerDataForTestingAsync();
        InvalidOperationException? failure = null;
        try { await runtime.SelectProxyAsync("Auto", "new"); }
        catch (InvalidOperationException exception) { failure = exception; }
        Assert.AreEqual(0, handler.Operations.Count(operation => operation == "close"), "An unconfirmed selection closed connections.");
        Assert.AreEqual("select", handler.Operations.Single());
        Assert.IsNotNull(failure);
        Assert.AreEqual(observed, runtime.Snapshot.ProxyGroups.Single(group => group.Name == "Auto").Current);
    }

    [TestMethod]
    public async Task FailedDisconnectReportsPartialSuccessWithoutChangingSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using ProxySwitchHandler handler = new ProxySwitchHandler { FailCloseAll = true };
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.UpdateSettingsAsync(new AppSettingsPatch(DisconnectConnectionsAfterProxySwitch: SettingPatchValue.Set(true)));
            runtime.AttachControllerForTesting(api, usingServiceCore: false);
            await runtime.RefreshControllerDataForTestingAsync();

            InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                runtime.SelectProxyAsync("Auto", "new"));

            Assert.AreEqual("节点已切换，但未能断开旧连接。", exception.Message);
            CollectionAssert.AreEqual(SelectionThenClose, handler.Operations.Take(2).ToArray());
            Assert.AreEqual("new", runtime.Snapshot.ProxyGroups.Single(group => group.Name == "Auto").Current);
            StringAssert.Contains(runtime.Snapshot.ErrorMessage, "节点已切换", StringComparison.Ordinal);
            Assert.IsTrue(runtime.Snapshot.Logs.Any(log => log.Message.Contains("未能断开旧连接", StringComparison.Ordinal)));
        }, async () =>
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacySelectionSurvivesRefreshAndDeletionCannotSelectADifferentProfileOnRestart(bool existingSettings)
    {
        for (int flags = 1; flags < 8; flags++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
            ConfigurationStore store = new(paths);
            List<ConfigurationProfile> profiles = [];
            foreach (string name in new[] { "A", "B", "C" })
            {
                ConfigurationProfile profile = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, name + ".yaml"), name);
                await RuntimeTestHelpers.WriteMetadataAsync(paths, profile with { IsActive = (flags & (1 << profiles.Count)) != 0 });
                profiles.Add(profile);
            }
            ConfigurationProfile expected = profiles.First(profile => (flags & (1 << profiles.IndexOf(profile))) != 0);
            if (existingSettings) { await File.WriteAllTextAsync(paths.SettingsFile, """{"schemaVersion":3,"activeConfigurationId":null,"futureFlag":17}"""); }
            await using (ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, candidateValidator: new AcceptingCandidateValidator()))
            {
                await runtime.InitializeAsync();
                Assert.AreEqual(expected.Id, runtime.Settings.ActiveConfigurationId, $"flags={flags}");
                Assert.AreEqual(expected.Name, runtime.Snapshot.Core.ConfigurationName);
                await runtime.ReloadConfigurationAsync(profiles.First(profile => profile.Id != expected.Id));
                Assert.AreEqual(expected.Id, runtime.Snapshot.Configurations.Single(profile => profile.IsActive).Id);
            }
            await using (ClashTrayRuntime restarted = RuntimeTestBuilder.Create(paths))
            {
                await restarted.InitializeAsync();
                Assert.AreEqual(expected.Id, restarted.Settings.ActiveConfigurationId);
                await restarted.DeleteConfigurationAsync(expected);
            }
            await using ClashTrayRuntime deleted = RuntimeTestBuilder.Create(paths);
            await deleted.InitializeAsync();
            Assert.IsNull(deleted.Settings.ActiveConfigurationId);
            Assert.IsFalse(deleted.Snapshot.Configurations.Any(profile => profile.IsActive));
            if (existingSettings)
            {
                using JsonDocument persisted = JsonDocument.Parse(await File.ReadAllTextAsync(paths.SettingsFile));
                Assert.AreEqual(17, persisted.RootElement.GetProperty("futureFlag").GetInt32());
            }
        }
    }

    [TestMethod]
    [DataRow("corrupt")]
    [DataRow("current")]
    [DataRow("future")]
    public async Task RecoveredAndExplicitlyEmptySettingsPreserveAnEmptySelectionAcrossRestarts(string state)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        ConfigurationProfile old = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "old.yaml"), "old");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, old with { IsActive = true });
        await File.WriteAllTextAsync(paths.SettingsFile, state switch
        {
            "current" => """{"schemaVersion":4,"activeConfigurationId":null}""",
            "future" => """{"schemaVersion":99,"activeConfigurationId":null,"futureFlag":17}""",
            _ => "{"
        });
        for (int start = 0; start < 2; start++)
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();
            Assert.IsNull(runtime.Settings.ActiveConfigurationId, $"state={state} start={start}");
            Assert.IsFalse(runtime.Snapshot.Configurations.Any(profile => profile.IsActive));
        }
    }

    [TestMethod]
    public async Task DeletingASiblingPreservesEveryCasingOfTheSavedActiveId()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        ConfigurationProfile active = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "A.yaml"), "A");
        string[] spellings = [active.Id, active.Id.ToUpperInvariant()];
        foreach (string spelling in spellings)
        {
            ConfigurationProfile sibling = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "B.yaml"), "B");
            await new SettingsStore(paths).SaveAsync(new AppSettings(ActiveConfigurationId: spelling));
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();
            await runtime.DeleteConfigurationAsync(sibling);
            Assert.AreEqual(active.Id, runtime.Snapshot.Configurations.Single(profile => profile.IsActive).Id);
            Assert.AreEqual(active.Name, runtime.Snapshot.Core.ConfigurationName);
        }
    }

    [TestMethod]
    public async Task RuntimeInitializationKeepsOnlyOneActiveConfiguration()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, first with { IsActive = true });
        await RuntimeTestHelpers.WriteMetadataAsync(paths, second with { IsActive = true });

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();

            Assert.AreEqual(1, runtime.Snapshot.Configurations.Count(configuration => configuration.IsActive));
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
        }, async () =>
        {
            await TestFixtureDirectory.DeleteAsync(root);
        });
    }

    [TestMethod]
    public async Task SelectingConfigurationWhileCoreIsStoppedCommitsWithoutStartingCore()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        Directory.CreateDirectory(paths.CoreRoot);
        File.Copy(Environment.ProcessPath!, paths.ManagedCoreExecutable);
        ManagedCoreMetadata metadata = new(
            "v0.0.0-test",
            new Uri("https://example.com/mihomo.zip"),
            new string('0', 64),
            new string('0', 64));
        await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(metadata));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
                paths,
                null,
                null,
                settings,
                candidateValidator: new AcceptingCandidateValidator());
            await runtime.InitializeAsync();

            await runtime.SetActiveConfigurationAsync(second.Id);

            Assert.AreEqual(second.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(CoreState.Stopped, runtime.Snapshot.Core.State);
            Assert.AreEqual("second", runtime.Snapshot.Core.ConfigurationName);
            Assert.AreEqual(second.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(1, settings.SaveCount);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task SelectingUnknownConfigurationDoesNotPersistOrChangeActiveSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
            await runtime.InitializeAsync();

            await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
                runtime.SetActiveConfigurationAsync("missing-configuration"));

            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(0, settings.SaveCount);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task FailedCandidateValidationDoesNotPersistOrChangeActiveSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
                paths,
                null,
                null,
                settings,
                candidateValidator: new RejectingCandidateValidator());
            await runtime.InitializeAsync();

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                runtime.SetActiveConfigurationAsync(second.Id));

            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(0, settings.SaveCount);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task StartupRecoversIncompleteSwitchBeforeUsingCandidateConfiguration()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        // The selection commit only lands in the final switch step, so a crash
        // at RuntimePromoted leaves the persisted selection on the previous
        // configuration and recovery must roll the switch back.
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(
            Guid.NewGuid(),
            ConfigurationSwitchSource.Manual,
            first.Id,
            second.Id,
            previousCoreWasRunning: false,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Unavailable,
            previousControllerGeneration: 0).WithStage(ConfigurationSwitchStage.RuntimePromoted);
        await journalStore.SaveAsync(journal);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
            await runtime.InitializeAsync();

            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(1, settings.SaveCount);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task StartupRecoveryKeepsCommittedCandidateSelectionAfterCrash()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        // The selection commit lands before the journal is cleared; a crash in
        // that window leaves the persisted selection on the candidate while the
        // journal still names the previous configuration.
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: second.Id));
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(
            Guid.NewGuid(),
            ConfigurationSwitchSource.Manual,
            first.Id,
            second.Id,
            previousCoreWasRunning: false,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Unavailable,
            previousControllerGeneration: 0).WithStage(ConfigurationSwitchStage.CoreRestarted);
        await journalStore.SaveAsync(journal);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
            await runtime.InitializeAsync();

            Assert.AreEqual(second.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(second.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(0, settings.SaveCount, "A committed selection must not be rolled back or rewritten by recovery.");
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [DataRow(ConfigurationSwitchStage.Prepared)]
    [DataRow(ConfigurationSwitchStage.CandidateValidated)]
    [DataRow(ConfigurationSwitchStage.NetworkStateSafeguarded)]
    [DataRow(ConfigurationSwitchStage.RuntimePromoted)]
    [DataRow(ConfigurationSwitchStage.CoreRestarted)]
    [DataRow(ConfigurationSwitchStage.RollingBack)]
    [DataRow(ConfigurationSwitchStage.RollbackFailed)]
    public async Task StartupRestoresPersistedSubscriptionBackupBeforeCompletingRecovery(ConfigurationSwitchStage interruptedStage)
    {
        await VerifyInterruptedRefreshAsync(interruptedStage, legacyMetadata: true);
        await VerifyInterruptedRefreshAsync(interruptedStage, legacyMetadata: false);
    }

    private static async Task VerifyInterruptedRefreshAsync(ConfigurationSwitchStage interruptedStage, bool legacyMetadata)
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        string id = "0123456789abcdef";
        string configurationPath = Path.Combine(paths.ConfigurationsRoot, $"{id}.yaml");
        ConfigurationProfile profile = new(
            id,
            "subscription",
            configurationPath,
            new Uri("https://subscription.invalid/config"),
            DateTimeOffset.UtcNow,
            false);
        await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, profile);
        if (!legacyMetadata) { await store.ListAsync(); }
        ConfigurationProfileBackup backup = await store.CaptureBackupAsync(profile);
        Guid backupId = Guid.NewGuid();
        await store.SavePersistentBackupAsync(backupId, profile, backup);
        await File.WriteAllTextAsync(configurationPath, "mixed-port: 7891\n");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, profile with { LastRefreshed = DateTimeOffset.UtcNow.AddMinutes(1) });

        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: id));
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(
            Guid.NewGuid(),
            ConfigurationSwitchSource.SubscriptionRefresh,
            id,
            id,
            previousCoreWasRunning: false,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Unavailable,
            previousControllerGeneration: 0)
            .WithContentBackup(backupId)
            .WithStage(interruptedStage);
        await journalStore.SaveAsync(journal);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
            await runtime.InitializeAsync();

            Assert.AreEqual("mixed-port: 7890\n", await File.ReadAllTextAsync(configurationPath));
            Assert.AreEqual(profile, (await store.ListAsync()).Single());
            using JsonDocument metadata = JsonDocument.Parse(await File.ReadAllBytesAsync(backup.MetadataPath));
            Assert.IsFalse(metadata.RootElement.TryGetProperty("subscriptionUri", out _));
            Assert.IsTrue(metadata.RootElement.TryGetProperty("subscriptionUriProtected", out _));
            if (!legacyMetadata)
            {
                CollectionAssert.AreEqual(backup.MetadataBytes, await File.ReadAllBytesAsync(backup.MetadataPath));
            }
            Assert.AreEqual(id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(1, settings.SaveCount);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
            Assert.IsFalse(Directory.EnumerateFiles(paths.ConfigurationSwitchBackupsRoot).Any());
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    public async Task ReimportingActiveConfigurationRefreshesSnapshotAfterNoOpSelection(int sequence)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        ConfigurationStore store = new(paths);
        string source = await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "active.yaml");
        string copy = Path.Combine(fixture.Root, "副本.yml");
        File.Copy(source, copy);
        ConfigurationProfile initial = await store.ImportLocalAsync(source, "old name");
        TestSettingsStore settings = new(new AppSettings(ActiveConfigurationId: initial.Id));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: settings,
            candidateValidator: new AcceptingCandidateValidator());
        await runtime.InitializeAsync();
        int saves = settings.SaveCount;
        string? publishedName = null;
        runtime.AppSnapshotChanged += (_, snapshot) => publishedName = snapshot.LocalDevice.ActiveConfigurationName;
        string[] names = ["开发", "Work & Home", "开发"];
        for (int step = 0; step < names.Length; step++)
        {
            string path = step == 1 ? copy : source;
            if ((sequence & (1 << step)) == 0)
            {
                await runtime.ImportLocalConfigurationAsync(path, names[step]);
            }
            else
            {
                await store.ImportLocalAsync(path, names[step]);
                await runtime.SetActiveConfigurationAsync(initial.Id);
            }
            ConfigurationProfile disk = (await store.ListAsync()).Single();
            ConfigurationProfile visible = runtime.Snapshot.Configurations.Single();
            Assert.AreEqual(initial.Id, disk.Id);
            Assert.AreEqual(initial.Path, disk.Path);
            Assert.AreEqual(names[step], disk.Name);
            Assert.AreEqual(disk with { IsActive = true }, visible);
            Assert.AreEqual(disk.Name, runtime.Snapshot.Core.ConfigurationName);
            Assert.AreEqual(disk.Name, publishedName);
            Assert.AreEqual(initial.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(saves, settings.SaveCount);
        }
    }

    [TestMethod]
    public async Task DeleteConfigurationDoesNotHoldReadRefreshBehindSettingsSave()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingSettingsStore settings = new(new AppSettings());
        FakeSystemProxyController proxy = new(SystemProxyState.Off);
        BlockingInstallService service = new();
        using RuntimeControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            proxy,
            new AcceptingCandidateValidator());
        Task? delete = null;
        Task? refresh = null;

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string source = Path.Combine(root, "source.yaml");
            await File.WriteAllTextAsync(source, "proxies: []\n");
            ConfigurationProfile profile = await runtime.ImportLocalConfigurationAsync(source);
            runtime.AttachControllerForTesting(api, usingServiceCore: true);
            profile = runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive);

            settings.BlockNextSave();
            delete = runtime.DeleteConfigurationAsync(profile);
            await settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            refresh = runtime.RefreshDataAsync();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(delete is { IsCompleted: false });

            settings.ReleaseSave();
            await Task.WhenAll(delete, refresh);
        }, async () =>
        {
            settings.ReleaseSave();
            if (delete is not null)
            {
                await delete.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (refresh is not null)
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task ReloadConfigurationDoesNotHoldReadRefreshDuringValidation()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile imported = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "reload.yaml"),
            "reload");
        BlockingCandidateValidator validator = new();
        TestSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            settings,
            null,
            validator);
        Task? reload = null;
        Task? refresh = null;

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.InitializeAsync();
            ConfigurationProfile profile = runtime.Snapshot.Configurations
                .Single(configuration => configuration.Id == imported.Id);
            validator.BlockNextValidation();
            reload = runtime.ReloadConfigurationAsync(profile);
            await validator.ValidationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            refresh = runtime.RefreshDataAsync();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(reload is { IsCompleted: false });

            validator.ReleaseValidation();
            await Task.WhenAll(reload, refresh);
        }, async () =>
        {
            validator.ReleaseValidation();
            if (reload is not null)
            {
                await reload.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (refresh is not null)
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }
}
