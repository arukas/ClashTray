using System.Net;
using System.Text;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeSubscriptionRefreshTests
{
    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ScheduledHttpFailureAndManualRecoveryReachTheDesktopAndDisk(bool initiallyActive, bool reimport)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        using LoopbackSubscriptionServer server = new("proxies: []\nrules:\n  - MATCH,DIRECT\n"u8.ToArray());
        Uri uri = new($"http://127.0.0.1:{server.Port}/scheduled.yaml");
        ConfigurationStore store = new(paths, candidateValidator: new AcceptingCandidateValidator());
        SubscriptionDownload download = await store.DownloadSubscriptionAsync(uri, "scheduled");
        DateTimeOffset oldSuccess = DateTimeOffset.UtcNow.AddDays(-2);
        ConfigurationProfile target = (await store.CommitSubscriptionDownloadAsync(
            download with { DownloadedAt = oldSuccess }, null, CancellationToken.None)).Profile;
        ConfigurationProfile sibling = await store.ImportSubscriptionAsync(new Uri(uri, "healthy.yaml"), "healthy");
        byte[] accepted = await File.ReadAllBytesAsync(target.Path);
        server.Unavailable = true;

        TestSettingsStore settings = new(new AppSettings(ActiveConfigurationId: initiallyActive ? target.Id : sibling.Id,
            SubscriptionRefreshHours: 1));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: settings,
            candidateValidator: new AcceptingCandidateValidator());
        TaskCompletionSource<SubscriptionScheduleInfo> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, app) =>
        {
            SubscriptionScheduleInfo? schedule = app.LocalDevice.SubscriptionSchedules?.SingleOrDefault(row => row.ProfileId == target.Id);
            if (schedule?.LastFailureAt is not null) { failed.TrySetResult(schedule); }
        };

        await runtime.InitializeAsync();
        SubscriptionScheduleInfo retry = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(oldSuccess, retry.LastSuccessAt);
        StringAssert.Contains(retry.LastFailureReason, "503", StringComparison.Ordinal);
        Assert.IsTrue((retry.NextRefreshAt!.Value - retry.LastFailureAt!.Value - TimeSpan.FromMinutes(1)).Duration() < TimeSpan.FromSeconds(1));
        CollectionAssert.AreEqual(accepted, await File.ReadAllBytesAsync(target.Path));
        Assert.AreEqual(oldSuccess, (await store.FindAsync(target.Id))!.LastRefreshed);

        server.Unavailable = false;
        if (reimport) { await runtime.ImportSubscriptionAsync(uri, "renamed"); }
        else { await runtime.RefreshSubscriptionAsync(target); }
        ConfigurationProfile committed = (await store.FindAsync(target.Id))!;
        Assert.IsTrue(committed.LastRefreshed > oldSuccess);
        SubscriptionScheduleInfo recovered = runtime.AppSnapshot.LocalDevice.SubscriptionSchedules!.Single(row => row.ProfileId == target.Id);
        Assert.AreEqual(committed.LastRefreshed, recovered.LastSuccessAt);
        Assert.AreEqual(committed.LastRefreshed!.Value.AddHours(1), recovered.NextRefreshAt);
        Assert.IsNull(recovered.LastFailureReason);
        Assert.IsNull(recovered.LastFailureAt);
        Assert.AreEqual(sibling.LastRefreshed, (await store.FindAsync(sibling.Id))!.LastRefreshed);
        Assert.AreEqual(initiallyActive || reimport ? target.Id : sibling.Id, runtime.Settings.ActiveConfigurationId);
    }

    [TestMethod]
    public async Task SlowDownloadDoesNotBlockDisablingSystemProxy()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using BlockingSubscriptionHandler handler = new(
            "# initial\nmixed-port: 17890\nproxies: []\n",
            "# refreshed\nmixed-port: 17890\nproxies: []\n");
        ConfigurationStore setupStore = new(paths, handler, new AcceptingCandidateValidator());
        ConfigurationProfile profile = await setupStore.ImportSubscriptionAsync(
            new Uri("https://example.test/subscription.yaml"),
            "sub");
        FakeSystemProxyController proxy = new(SystemProxyState.On);
        TestSettingsStore settings = new(new AppSettings(
            SystemProxyEnabled: true,
            ControllerPort: RuntimeTestHelpers.CreatePortSafeSettings().ControllerPort));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            settings,
            proxy,
            new AcceptingCandidateValidator(),
            subscriptionHttpMessageHandler: handler);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            handler.BlockNextDownload();
            Task refresh = runtime.RefreshSubscriptionAsync(profile);
            await handler.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await runtime.SetSystemProxyAsync(false).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.AreEqual(SystemProxyState.Off, proxy.State);
            Assert.IsFalse(refresh.IsCompleted, "The subscription download must still be in flight.");

            handler.ReleaseDownload();
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(SystemProxyState.Off, runtime.Snapshot.SystemProxy);
        }, async () =>
        {
            handler.ReleaseDownload();
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task DeletingSubscriptionDuringDownloadDoesNotResurrectIt()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using BlockingSubscriptionHandler handler = new(
            "# initial\nmixed-port: 17890\nproxies: []\n",
            "# refreshed\nmixed-port: 17890\nproxies: []\n");
        ConfigurationStore setupStore = new(paths, handler, new AcceptingCandidateValidator());
        ConfigurationProfile profile = await setupStore.ImportSubscriptionAsync(
            new Uri("https://example.test/subscription.yaml"),
            "sub");
        TestSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            subscriptionHttpMessageHandler: handler);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.InitializeAsync();
            handler.BlockNextDownload();
            Task refresh = runtime.RefreshSubscriptionAsync(
                runtime.Snapshot.Configurations.Single(configuration => configuration.Id == profile.Id));
            await handler.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await runtime.DeleteConfigurationAsync(
                    runtime.Snapshot.Configurations.Single(configuration => configuration.Id == profile.Id))
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsFalse(File.Exists(profile.Path));
            Assert.IsFalse(File.Exists(Path.Combine(paths.ConfigurationsRoot, $"{profile.Id}.json")));

            handler.ReleaseDownload();
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(File.Exists(profile.Path));
            Assert.IsFalse(File.Exists(Path.Combine(paths.ConfigurationsRoot, $"{profile.Id}.json")));
            Assert.IsFalse(runtime.Snapshot.Configurations.Any(configuration => configuration.Id == profile.Id));
            Assert.AreEqual(SubscriptionState.Idle, runtime.Snapshot.Subscription);
        }, async () =>
        {
            handler.ReleaseDownload();
            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task ShutdownCancelsManualSubscriptionDownloadBeforeReleasingRuntime()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using BlockingSubscriptionHandler handler = new(
            "# initial\nmixed-port: 17890\nproxies: []\n",
            "# refreshed\nmixed-port: 17890\nproxies: []\n");
        ConfigurationStore setupStore = new(paths, handler, new AcceptingCandidateValidator());
        ConfigurationProfile profile = await setupStore.ImportSubscriptionAsync(
            new Uri("https://example.test/subscription.yaml"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths, candidateValidator: new AcceptingCandidateValidator(), subscriptionHttpMessageHandler: handler);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            handler.BlockNextDownload();
            Task refresh = runtime.RefreshSubscriptionAsync(profile);
            await handler.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await runtime.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<OperationCanceledException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.AreEqual(SubscriptionState.Idle, runtime.Snapshot.Subscription);
            Assert.AreEqual(profile.LastRefreshed, (await setupStore.ListAsync()).Single().LastRefreshed);
        }, async () =>
        {
            handler.ReleaseDownload();
            await runtime.DisposeAsync();
            await TestFixtureDirectory.DeleteAsync(root);
        });
    }

    [TestMethod]
    public async Task RefreshPreservesPendingConfigurationRecovery()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using BlockingSubscriptionHandler handler = new(
            "mixed-port: 17890\nproxies: []\n",
            "mixed-port: 17891\nproxies: []\n");
        ConfigurationStore store = new(paths, handler, new AcceptingCandidateValidator());
        ConfigurationProfile profile = await store.ImportSubscriptionAsync(new Uri("https://example.test/subscription.yaml"));
        TestSettingsStore settings = new(new AppSettings(ActiveConfigurationId: profile.Id));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths, settingsStore: settings, candidateValidator: new AcceptingCandidateValidator(),
            subscriptionHttpMessageHandler: handler);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.InitializeAsync();
            ConfigurationSwitchJournalStore journals = new(paths);
            ConfigurationSwitchJournal pending = ConfigurationSwitchJournal.Create(
                ConfigurationSwitchSource.SubscriptionRefresh, profile.Id, profile.Id, false,
                false, SystemProxyState.Off, false, TunState.Off, 0)
                .WithContentBackup(Guid.NewGuid());
            await journals.SaveAsync(pending);
            handler.BlockNextDownload();
            handler.ReleaseDownload();

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.RefreshSubscriptionAsync(profile));
            Assert.AreEqual(pending.OperationId, (await journals.LoadAsync()).Journal?.OperationId);
            Assert.AreEqual(profile.LastRefreshed, (await store.ListAsync()).Single().LastRefreshed);
            StringAssert.Contains(await File.ReadAllTextAsync(profile.Path), "17890", StringComparison.Ordinal);
        }, async () =>
        {
            await runtime.DisposeAsync();
            await TestFixtureDirectory.DeleteAsync(root);
        });
    }

    private sealed class BlockingSubscriptionHandler(string initialBody, string refreshedBody) : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blockNextDownload;
        private int _blocked;

        public TaskCompletionSource<bool> DownloadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void BlockNextDownload() => Volatile.Write(ref _blockNextDownload, 1);

        public void ReleaseDownload() => _release.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            bool shouldBlock = Interlocked.Exchange(ref _blockNextDownload, 0) == 1
                || Volatile.Read(ref _blocked) == 1;
            if (shouldBlock)
            {
                Volatile.Write(ref _blocked, 1);
                DownloadStarted.TrySetResult(true);
                await _release.Task.WaitAsync(cancellationToken);
            }

            string body = Volatile.Read(ref _blocked) == 1 ? refreshedBody : initialBody;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/yaml")
            };
        }
    }
}
