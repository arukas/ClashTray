using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeRecoveryTests
{
    [TestMethod]
    [DataRow(ConfigurationSwitchStage.Committed, true)]
    [DataRow(ConfigurationSwitchStage.Committed, false)]
    [DataRow(ConfigurationSwitchStage.RolledBack, true)]
    [DataRow(ConfigurationSwitchStage.RolledBack, false)]
    [DataRow(ConfigurationSwitchStage.PreparingBackup, true)]
    [DataRow(ConfigurationSwitchStage.PreparingBackup, false)]
    public async Task TerminalSubscriptionRetainsCleanupOwnershipUntilItsBackupIsGone(ConfigurationSwitchStage stage, bool blockBackup)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        ConfigurationProfile profile = await ImportConfigurationAsync(paths, fixture.Root, "active");
        Guid backupId = Guid.NewGuid();
        Guid unrelatedId = Guid.NewGuid();
        ConfigurationProfileBackup backup = await store.CaptureBackupAsync(profile);
        await store.SavePersistentBackupAsync(backupId, profile, backup);
        await store.SavePersistentBackupAsync(unrelatedId, profile, backup);
        const string currentContent = "rules: ['MATCH,DIRECT']\n";
        await File.WriteAllTextAsync(profile.Path, currentContent);
        string backupPath = Path.Combine(paths.ConfigurationSwitchBackupsRoot, $"{backupId:N}.json");
        string unrelated = Path.Combine(paths.ConfigurationSwitchBackupsRoot, $"{unrelatedId:N}.json");
        ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(ConfigurationSwitchSource.SubscriptionRefresh, profile.Id, profile.Id,
            false, false, SystemProxyState.Off, false, TunState.Off, 0).WithContentBackup(backupId).WithStage(stage);
        ConfigurationSwitchJournalStore journals = new(paths);
        await journals.SaveAsync(journal);
        TestSettingsStore settings = new(new AppSettings(ActiveConfigurationId: profile.Id));
        using (FileStream held = File.OpenRead(blockBackup ? backupPath : paths.ConfigurationSwitchJournalFile))
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: settings);
            await runtime.InitializeAsync();
            Assert.AreEqual(journal, (await journals.LoadAsync()).Journal, "Cleanup must retain the durable terminal marker for retry.");
            Assert.AreEqual(blockBackup, File.Exists(backupPath));
            Assert.AreEqual(currentContent, await File.ReadAllTextAsync(profile.Path));
        }
        await using (ClashTrayRuntime next = RuntimeTestBuilder.Create(paths, settingsStore: settings))
        {
            await next.InitializeAsync();
            Assert.AreEqual(profile.Id, next.Settings.ActiveConfigurationId);
            Assert.AreEqual(currentContent, await File.ReadAllTextAsync(profile.Path));
        }
        Assert.IsFalse(File.Exists(backupPath));
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        Assert.IsTrue(File.Exists(unrelated));
    }

    [TestMethod]
    [DataRow(ConfigurationSwitchStage.PreparingBackup)]
    [DataRow(ConfigurationSwitchStage.Committed)]
    public async Task StartupWaitsForAdmittedOperationsBeforeTouchingRecoveryFiles(ConfigurationSwitchStage stage)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationSwitchJournalStore journals = new(paths);
        Guid backupId = Guid.NewGuid();
        ConfigurationSwitchJournal journal = CreateRecoveryJournal("old", "new", false, backupId).WithStage(stage);
        await journals.SaveAsync(journal);
        string backupPath = paths.ConfigurationSwitchBackupFile(backupId);
        await File.WriteAllTextAsync(backupPath, "fixture");
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
        using OperationGate.Lease held = await runtime.AcquireSharedOperationForTestingAsync();
        Task initializing = runtime.InitializeAsync(deadline.Token);

        // A second reader queues exactly when startup is waiting to become the writer.
        Task<OperationGate.Lease> next;
        while ((next = runtime.AcquireSharedOperationForTestingAsync()).IsCompletedSuccessfully)
        {
            (await next).Dispose();
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        bool retained = File.Exists(backupPath) && File.Exists(paths.ConfigurationSwitchJournalFile);
        held.Dispose();
        (await next.WaitAsync(deadline.Token)).Dispose();
        await initializing.WaitAsync(deadline.Token);
        Assert.IsTrue(retained, "Startup touched recovery files while another operation owned the lane.");
        Assert.IsFalse(File.Exists(backupPath));
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
    }

    [TestMethod]
    public async Task UnreadableJournalPreventsAutomaticStartUntilRecoveryCanBeInspected()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationProfile profile = await ImportConfigurationAsync(paths, fixture.Root, "active");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(profile.Id) with { StartCoreAutomatically = true });
        ConfigurationSwitchJournalStore journals = new(paths);
        ConfigurationSwitchJournal pending = CreateRecoveryJournal(profile.Id, profile.Id, previousCoreWasRunning: false);
        await journals.SaveAsync(pending);
        RecordingServicePipeClient service = new(CoreState.Stopped, settings.Settings);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, service, settings);

        await using (FileStream held = new(paths.ConfigurationSwitchJournalFile, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            await runtime.InitializeAsync();
            CollectionAssert.DoesNotContain(service.Commands.ToArray(), ServiceCommand.StartCore);
            Assert.AreEqual(CoreState.Stopped, runtime.Snapshot.Core.State);
            StringAssert.Contains(runtime.Snapshot.ErrorMessage, "无法读取", StringComparison.Ordinal);
        }

        Assert.AreEqual(pending, (await journals.LoadAsync()).Journal);
    }

    [TestMethod]
    public async Task StartupRecoveryRestartsRunningCoreAndClearsJournalAndBackup()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationStore store = new(paths);
        string id = "0123456789abcdef";
        string configurationPath = Path.Combine(paths.ConfigurationsRoot, $"{id}.yaml");
        const string originalContent = "mixed-port: 7890\nproxies: []\nproxy-groups: []\nrules: []\n";
        ConfigurationProfile profile = new(
            id,
            "subscription",
            configurationPath,
            new Uri("https://subscription.invalid/config"),
            DateTimeOffset.UtcNow,
            false);
        await File.WriteAllTextAsync(configurationPath, originalContent);
        await RuntimeTestHelpers.WriteMetadataAsync(paths, profile);
        ConfigurationProfileBackup backup = await store.CaptureBackupAsync(profile);
        Guid backupId = Guid.NewGuid();
        await store.SavePersistentBackupAsync(backupId, profile, backup);
        await File.WriteAllTextAsync(configurationPath, "mixed-port: 7891\n");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(id));
        ConfigurationSwitchJournalStore journalStore = new(paths);
        await journalStore.SaveAsync(CreateRecoveryJournal(
            id,
            id,
            previousCoreWasRunning: true,
            contentBackupId: backupId));
        RecordingServicePipeClient service = new(CoreState.Running, settings.Settings);
        using RecoveryControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        await runtime.InitializeAsync();

        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
        Assert.IsNull(runtime.Snapshot.ErrorMessage);
        Assert.AreEqual(originalContent, await File.ReadAllTextAsync(configurationPath));
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        Assert.IsFalse(Directory.EnumerateFiles(paths.ConfigurationSwitchBackupsRoot).Any());
        CollectionAssert.AreEqual(
            new[] { ServiceCommand.GetStatus, ServiceCommand.StopCore, ServiceCommand.StartCore },
            service.Commands.ToArray());
    }

    [TestMethod]
    public async Task StartupRecoveryKeepsJournalWhenRestartedCoreFailsHealthCheck()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationProfile first = await ImportConfigurationAsync(paths, root, "first");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(first.Id));
        ConfigurationSwitchJournalStore journalStore = new(paths);
        await journalStore.SaveAsync(CreateRecoveryJournal(
            first.Id,
            first.Id,
            previousCoreWasRunning: true));
        RecordingServicePipeClient service = new(CoreState.Running, settings.Settings);
        using RecoveryControllerHandler handler = new();
        handler.FailAllVersionRequests();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        List<string?> observedErrorMessages = new();
        runtime.SnapshotChanged += (_, snapshot) =>
        {
            lock (observedErrorMessages)
            {
                observedErrorMessages.Add(snapshot.ErrorMessage);
            }
        };

        await runtime.InitializeAsync();

        Assert.IsTrue(File.Exists(paths.ConfigurationSwitchJournalFile));
        lock (observedErrorMessages)
        {
            Assert.IsTrue(
                observedErrorMessages.Any(message =>
                    message?.Contains("旧核心未能通过健康检查", StringComparison.Ordinal) == true),
                "The incomplete-recovery message must be published to the snapshot.");
        }

        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsFalse(runtime.IsCoreHealthConfirmedForTesting);
        ServiceCommand[] commands = service.Commands.ToArray();
        CollectionAssert.Contains(commands, ServiceCommand.StopCore);
        CollectionAssert.Contains(commands, ServiceCommand.StartCore);
    }

    [TestMethod]
    public async Task StartupRecoveryStopsCoreAndKeepsJournalWhenContentBackupIsMissing()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile first = await ImportConfigurationAsync(paths, root, "first");
        ConfigurationProfile second = await ImportConfigurationAsync(paths, root, "second");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(second.Id));
        ConfigurationSwitchJournalStore journalStore = new(paths);
        await journalStore.SaveAsync(CreateRecoveryJournal(
            first.Id,
            second.Id,
            previousCoreWasRunning: true,
            contentBackupId: Guid.NewGuid()));
        RecordingServicePipeClient service = new(CoreState.Running, settings.Settings);
        using RecoveryControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        await runtime.InitializeAsync();

        Assert.AreEqual(
            "配置切换恢复记录仍未完成，旧订阅内容无法确认，核心已保持停止。",
            runtime.Snapshot.ErrorMessage);
        Assert.AreEqual(CoreState.Stopped, runtime.Snapshot.Core.State);
        Assert.IsTrue(File.Exists(paths.ConfigurationSwitchJournalFile));
        CollectionAssert.Contains(service.Commands.ToArray(), ServiceCommand.StopCore);
    }

    [TestMethod]
    public async Task StartupRecoveryStartsStoppedCoreWhenJournalRecordedRunningCore()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationProfile first = await ImportConfigurationAsync(paths, root, "first");
        ConfigurationProfile second = await ImportConfigurationAsync(paths, root, "second");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(first.Id));
        ConfigurationSwitchJournalStore journalStore = new(paths);
        await journalStore.SaveAsync(CreateRecoveryJournal(
            first.Id,
            second.Id,
            previousCoreWasRunning: true));
        RecordingServicePipeClient service = new(CoreState.Stopped, settings.Settings);
        using RecoveryControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        await runtime.InitializeAsync();

        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        CollectionAssert.AreEqual(
            new[] { ServiceCommand.GetStatus, ServiceCommand.StartCore },
            service.Commands.ToArray());
    }

    [TestMethod]
    public async Task RefusedStopReconfirmsOriginalCoreWithoutAnotherStop() =>
        await VerifyRefusedStopsAsync(1, 0);

    [TestMethod]
    [DataRow(3, 0)]
    [DataRow(2, 1)]
    public async Task RepeatedRefusalsRequireFreshHealthChecks(int attempts, int transientFailures) =>
        await VerifyRefusedStopsAsync(attempts, transientFailures);

    private static async Task VerifyRefusedStopsAsync(int attempts, int transientFailures)
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile first = await ImportConfigurationAsync(paths, root, "first");
        ConfigurationProfile second = await ImportConfigurationAsync(paths, root, "second");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(first.Id));
        RecordingServicePipeClient service = new(CoreState.Running, settings.Settings) { RefuseStop = true };
        using RecoveryControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, service, settings,
            new FakeSystemProxyController(SystemProxyState.Off), new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);
        await runtime.InitializeAsync();
        CoreRuntimeBinding? original = runtime.ActiveRuntimeBinding;
        Assert.IsNotNull(original);
        int before = 0;
        service.OnRefusal = () =>
        {
            before = handler.VersionRequests;
            handler.FailNextVersionRequests(transientFailures);
        };
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            InvalidOperationException failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => runtime.SetActiveConfigurationAsync(second.Id));
            Assert.AreEqual(attempt, service.Commands.Count(command => command == ServiceCommand.StopCore));
            Assert.IsFalse(service.Commands.Contains(ServiceCommand.StartCore));
            Assert.IsTrue(handler.VersionRequests - before > transientFailures);
            Assert.AreSame(original, runtime.ActiveRuntimeBinding);
            Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, settings.Settings.ActiveConfigurationId);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
            StringAssert.Contains(failure.Message, "TUN 路由仍在使用", StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public async Task FailedSwitchRollbackRestoresPreviousConfigurationSelection()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationProfile first = await ImportConfigurationAsync(paths, root, "first");
        ConfigurationProfile second = await ImportConfigurationAsync(paths, root, "second");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(first.Id));
        RecordingServicePipeClient service = new(CoreState.Stopped, settings.Settings);
        using RecoveryControllerHandler handler = new();
        handler.FailAllVersionRequests();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        await runtime.InitializeAsync();
        runtime.AttachControllerForTesting(api, usingServiceCore: true);

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            runtime.SetActiveConfigurationAsync(second.Id));

        StringAssert.Contains(exception.Message, "旧配置恢复失败", StringComparison.Ordinal);
        StringAssert.Contains(exception.Message, "重试", StringComparison.Ordinal);
        Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
        Assert.AreEqual(
            first.Id,
            runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
        Assert.AreEqual(1, settings.SaveCount);
        ConfigurationSwitchJournalLoadResult journalLoad =
            await new ConfigurationSwitchJournalStore(paths).LoadAsync();
        Assert.IsNotNull(journalLoad.Journal);
        Assert.AreEqual(ConfigurationSwitchStage.RollbackFailed, journalLoad.Journal.Stage);
    }

    [TestMethod]
    [DataRow("failure")]
    [DataRow("cancel")]
    [DataRow("invalid")]
    [DataRow("stop-refused")]
    public async Task RunningCoreStaysAttachedUntilPreparationSucceedsAndStopIsAllowed(string outcome)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        TaskCompletionSource<ServiceResponse> preparation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RecordingServicePipeClient service = new(CoreState.Running, new AppSettings())
        {
            Preparation = preparation.Task,
            RefuseStop = outcome == "stop-refused"
        };
        using RecoveryControllerHandler handler = new();
        using HttpClient client = new(handler);
        MihomoApiClient api = new(client, new Uri("http://127.0.0.1:19090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, service, null,
            controllerApiFactory: () => api);
        runtime.AttachControllerForTesting(api, usingServiceCore: true);
        using CancellationTokenSource lifetime = new();
        Task<string> update = runtime.InstallCoreUpdateAsync(new CoreUpdateManifest("v1.19.30",
            new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.30.zip"),
            new string('0', 64)), lifetime.Token);
        await service.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsFalse(service.Commands.Contains(ServiceCommand.StopCore));
        if (outcome == "cancel")
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => update);
        }
        else
        {
            preparation.SetResult(new ServiceResponse(Guid.NewGuid(), outcome != "failure", TunState.Off,
                Payload: outcome == "invalid" ? "mihomo.exe" : Guid.NewGuid().ToString("D")));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => update);
        }
        Assert.AreEqual(outcome == "stop-refused", service.Commands.Contains(ServiceCommand.StopCore));
        Assert.IsFalse(service.Commands.Contains(ServiceCommand.InstallCore));
        Assert.IsFalse(service.Commands.Contains(ServiceCommand.StartCore));
        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
    }

    [TestMethod]
    public async Task CoreUpdateRollbackRestoresOldCoreWhenNewCoreFailsHealthCheck()
    {
        await using TestFixtureDirectory fixture = new();
        string root = fixture.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await PrepareManagedCoreAsync(paths);
        ConfigurationProfile profile = await ImportConfigurationAsync(paths, root, "active");
        TestSettingsStore settings = new(RuntimeTestHelpers.CreatePortSafeSettings(profile.Id));
        RecordingServicePipeClient service = new(CoreState.Stopped, settings.Settings);
        using RecoveryControllerHandler handler = new();
        handler.FailNextVersionRequests(5);
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri($"http://127.0.0.1:{settings.Settings.ControllerPort}/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            new FakeSystemProxyController(SystemProxyState.Off),
            new AcceptingCandidateValidator(),
            ownership: new FixtureCoreOwnershipObservationSource(), controllerApiFactory: () => api);

        await runtime.InitializeAsync();
        runtime.AttachControllerForTesting(api, usingServiceCore: true);

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            runtime.InstallCoreUpdateAsync(new CoreUpdateManifest(
                "v1.19.30",
                new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.30.zip"),
                new string('0', 64))));

        Assert.AreEqual("核心更新健康检查失败，已自动回滚并恢复旧核心。", exception.Message);
        CollectionAssert.AreEqual(new[] { ServiceCommand.PrepareCoreUpdate, ServiceCommand.StopCore, ServiceCommand.InstallCore },
            service.Commands.SkipWhile(command => command != ServiceCommand.PrepareCoreUpdate).Take(3).ToArray());
        Assert.AreEqual(1, service.Commands.Count(command => command == ServiceCommand.InstallCore));
        Assert.AreEqual(1, service.Commands.Count(command => command == ServiceCommand.RollbackCore));
        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
        Assert.IsTrue(runtime.Snapshot.Logs.Any(log =>
            log.Message.Contains("已自动回滚并恢复旧核心", StringComparison.Ordinal)));
    }

    private static ConfigurationSwitchJournal CreateRecoveryJournal(
        string previousConfigurationId,
        string candidateConfigurationId,
        bool previousCoreWasRunning,
        Guid? contentBackupId = null) =>
        ConfigurationSwitchJournal.Create(
            Guid.NewGuid(),
            ConfigurationSwitchSource.Manual,
            previousConfigurationId,
            candidateConfigurationId,
            previousCoreWasRunning,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Unavailable,
            previousControllerGeneration: 0)
            .WithContentBackup(contentBackupId)
            .WithStage(ConfigurationSwitchStage.RuntimePromoted);

    private static async Task PrepareManagedCoreAsync(AppPaths paths)
    {
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CoreRoot);
        File.Copy(Environment.ProcessPath!, paths.ManagedCoreExecutable);
        ManagedCoreMetadata metadata = new(
            "v0.0.0-test",
            new Uri("https://example.test/mihomo.zip"),
            new string('0', 64),
            new string('0', 64));
        await File.WriteAllTextAsync(
            paths.ManagedCoreMetadata,
            JsonSerializer.Serialize(metadata));
    }

    private static async Task<ConfigurationProfile> ImportConfigurationAsync(
        AppPaths paths,
        string root,
        string name)
    {
        string source = Path.Combine(root, $"{name}.yaml");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            source,
            $"# {name}\nmixed-port: 7890\nproxies: []\nproxy-groups: []\nrules: []\n");
        ConfigurationStore store = new(paths);
        return await store.ImportLocalAsync(source, name);
    }

    private sealed class RecordingServicePipeClient : IServicePipeClient
    {
        private int _running;

        private readonly AppSettings _settings;

        public RecordingServicePipeClient(CoreState initialCoreState, AppSettings settings)
        {
            _running = initialCoreState == CoreState.Running ? 1 : 0;
            _settings = settings;
        }

        public Task<ServiceResponse>? Preparation { get; init; }
        public TaskCompletionSource Preparing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action? OnRefusal { get; set; }
        public bool RefuseStop { get; init; }
        public ConcurrentQueue<ServiceCommand> Commands { get; } = new();

        public Task<ServiceResponse> SendAsync(
            ServiceCommand command,
            string? payload = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Commands.Enqueue(command);
            if (command == ServiceCommand.PrepareCoreUpdate && Preparation is not null)
            {
                Preparing.TrySetResult();
                return Preparation.WaitAsync(cancellationToken);
            }
            if (command == ServiceCommand.StartCore)
            {
                Volatile.Write(ref _running, 1);
            }
            else if (command == ServiceCommand.StopCore)
            {
                if (RefuseStop)
                {
                    OnRefusal?.Invoke();
                    return Task.FromResult(new ServiceResponse(Guid.NewGuid(), false, TunState.Unknown,
                        Error: "TUN 路由仍在使用", Core: CoreState.Running));
                }
                Volatile.Write(ref _running, 0);
            }

            CoreState core = Volatile.Read(ref _running) == 1
                ? CoreState.Running
                : CoreState.Stopped;
            return Task.FromResult(new ServiceResponse(
                Guid.NewGuid(),
                true,
                TunState.Off,
                Payload: command == ServiceCommand.PrepareCoreUpdate ? Guid.NewGuid().ToString("D") : "mihomo.exe",
                Core: core,
                RuntimeBinding: core == CoreState.Running
                    ? RuntimeTestHelpers.CreateRuntimeBinding(_settings)
                    : null));
        }
    }

    private sealed class RecoveryControllerHandler : HttpMessageHandler
    {
        private int _versionRequests;
        public int VersionRequests => Volatile.Read(ref _versionRequests);
        private int _failAllVersionRequests;
        private int _remainingVersionFailures;

        public void FailAllVersionRequests() => Volatile.Write(ref _failAllVersionRequests, 1);

        public void FailNextVersionRequests(int count) =>
            Volatile.Write(ref _remainingVersionFailures, count);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/version")
            {
                Interlocked.Increment(ref _versionRequests);
                if (Volatile.Read(ref _failAllVersionRequests) == 1 || TryConsumeVersionFailure())
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent("simulated controller failure")
                    });
                }

                return Task.FromResult(JsonResponse("{\"version\":\"v1.19.30\"}"));
            }

            string body = path switch
            {
                "/configs" => "{\"mode\":\"rule\",\"allow-lan\":false,\"ipv6\":false,\"tun\":{\"enable\":false}}",
                "/proxies" => "{\"proxies\":{}}",
                "/traffic" => "{\"upTotal\":0,\"downTotal\":0,\"up\":0,\"down\":0}\n",
                "/memory" => "{\"inuse\":0}\n",
                "/connections" => "{\"connections\":[]}",
                "/rules" => "{\"rules\":[]}",
                "/providers/proxies" => "{\"providers\":{}}",
                "/providers/rules" => "{\"providers\":{}}",
                _ => "{}"
            };
            return Task.FromResult(JsonResponse(body));
        }

        private bool TryConsumeVersionFailure()
        {
            while (true)
            {
                int remaining = Volatile.Read(ref _remainingVersionFailures);
                if (remaining <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _remainingVersionFailures, remaining - 1, remaining) == remaining)
                {
                    return true;
                }
            }
        }

        private static HttpResponseMessage JsonResponse(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
    }
}
