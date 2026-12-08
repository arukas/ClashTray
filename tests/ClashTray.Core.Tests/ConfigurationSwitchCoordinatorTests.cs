using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ConfigurationSwitchCoordinatorTests
{
    [TestMethod]
    [DataRow(ConfigurationSwitchSource.NetworkRule, false)]
    [DataRow(ConfigurationSwitchSource.NetworkRule, true)]
    [DataRow(ConfigurationSwitchSource.NetworkDefault, false)]
    [DataRow(ConfigurationSwitchSource.NetworkDefault, true)]
    public async Task ObsoleteNetworkIntentRollsBackBeforePersistingTheCandidate(ConfigurationSwitchSource source, bool running)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        ConfigurationStore profiles = new(paths);
        ConfigurationProfile candidate = await profiles.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "candidate.yaml"));
        SettingsStore settings = new(paths);
        AppSettings previous = new(ActiveConfigurationId: "previous");
        await settings.SaveAsync(previous);
        AppSettings current = previous;
        ConfigurationSwitchRuntimeState before = new(previous.ActiveConfigurationId, running, false,
            SystemProxyState.Off, false, TunState.Off, 0, previous);
        using CancellationTokenSource obsolete = new();
        bool committed = false;
        bool restartedPrevious = false;
        ConfigurationSwitchEffects effects = new(
            (_, _) => Task.CompletedTask,
            (_, _) => obsolete.CancelAsync(),
            (_, _) => { restartedPrevious = true; return Task.CompletedTask; },
            async (profile, _) =>
            {
                current = current with { ActiveConfigurationId = profile.Id };
                if (!running) { await obsolete.CancelAsync(); }
            },
            async (_, token) => { committed = true; await settings.SaveAsync(current, token); },
            async (_, token) => { current = previous; await settings.SaveAsync(previous, token); },
            () => true, () => { });
        using OperationGate gate = new();
        using OperationGate.Lease lease = await gate.AcquireAsync();
        ConfigurationSwitchOperations operations = new(lease, profiles, () => current, _ => Task.FromResult(before), effects);
        await using ConfigurationSwitchCoordinator coordinator = new(new(paths));
        ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
            ConfigurationSwitchRequest.Create(source, candidate.Id, expectedNetworkRevision: 1), operations, obsolete.Token);
        Assert.AreEqual(ConfigurationSwitchOutcome.RolledBack, result.Outcome);
        Assert.IsFalse(committed);
        Assert.AreEqual(previous, current);
        Assert.AreEqual(previous.ActiveConfigurationId, (await settings.LoadAsync()).ActiveConfigurationId);
        Assert.AreEqual(running, restartedPrevious);
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
    }

    [TestMethod]
    [DataRow(ConfigurationSwitchSource.Manual)]
    [DataRow(ConfigurationSwitchSource.SubscriptionRefresh)]
    public async Task FailedDurableCommitRestoresThePreviouslyAppliedSelection(ConfigurationSwitchSource source)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationSwitchJournalStore journals = new(paths);
        FakeSwitchOperations operations = new(CreateProfile("new")) { JournalPathToLockOnApply = paths.ConfigurationSwitchJournalFile };
        await using ConfigurationSwitchCoordinator coordinator = new(journals);
        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(ConfigurationSwitchRequest.Create(source, "new"), operations);
            Assert.IsTrue(operations.Applied);
            Assert.IsTrue(operations.RolledBack);
            Assert.AreEqual("old", operations.CurrentConfigurationId);
            Assert.AreNotEqual(ConfigurationSwitchOutcome.Committed, result.Outcome);
            Assert.IsNotNull((await journals.LoadAsync()).Journal);
        }
        finally
        {
            if (operations.JournalBlocker is { } blocker)
            {
                await blocker.DisposeAsync();
            }
        }
    }

    [TestMethod]
    [DataRow("old")]
    [DataRow("new")]
    public async Task UnreadablePendingOperationCannotBeReplacedOrReportedAsSuccessful(string target)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationSwitchJournalStore journals = new(paths);
        ConfigurationSwitchJournal pending = ConfigurationSwitchJournal.Create(ConfigurationSwitchSource.Manual, "first", "other",
            false, false, SystemProxyState.Off, false, TunState.Off, 0);
        await journals.SaveAsync(pending);
        FakeSwitchOperations operations = new(CreateProfile(target));
        await using ConfigurationSwitchCoordinator coordinator = new(journals);
        using (FileStream blocker = new(paths.ConfigurationSwitchJournalFile, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, target), operations);
            Assert.AreEqual(ErrorCode.ConfigurationSwitchRecoveryRequired, result.ErrorCode);
            Assert.IsFalse(operations.Applied);
        }
        Assert.AreEqual(pending, (await journals.LoadAsync()).Journal);
    }

    [TestMethod]
    [DataRow("old", false)]
    [DataRow("new", false)]
    [DataRow("new", true)]
    public async Task LockedBackupPreservesTheFinalDecisionAndRetriesOnlyCleanup(string target, bool failApply)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationSwitchJournalStore journals = new(paths);
        ConfigurationSwitchRequest request = ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.SubscriptionRefresh, target);
        Guid backupId = Guid.NewGuid();
        string backupPath = paths.ConfigurationSwitchBackupFile(backupId);
        await File.WriteAllTextAsync(backupPath, "fixture backup");
        ConfigurationSwitchJournal prepared = ConfigurationSwitchJournal.Create(request.OperationId, request.Source, "old", target,
            false, false, SystemProxyState.Off, false, TunState.Off, 0).WithContentBackup(backupId);
        await journals.SaveAsync(prepared);
        FakeSwitchOperations operations = new(CreateProfile(target)) { FailApply = failApply };
        await using ConfigurationSwitchCoordinator coordinator = new(journals);
        await using (FileStream held = File.OpenRead(backupPath))
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(request, operations);
            ConfigurationSwitchOutcome expected = failApply ? ConfigurationSwitchOutcome.RolledBack
                : target == "old" ? ConfigurationSwitchOutcome.NoOp : ConfigurationSwitchOutcome.Committed;
            Assert.AreEqual(expected, result.Outcome);
            Assert.IsNotNull(result.CleanupWarning);
            Assert.AreEqual(failApply ? ConfigurationSwitchStage.RolledBack : ConfigurationSwitchStage.Committed,
                (await journals.LoadAsync()).Journal?.Stage);
            Assert.AreEqual(failApply ? "old" : target, operations.CurrentConfigurationId);
            Assert.AreEqual(failApply, operations.RolledBack);
        }

        ConfigurationSwitchRequest retry = ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, operations.CurrentConfigurationId!);
        Assert.AreEqual(ConfigurationSwitchOutcome.NoOp, (await coordinator.ExecuteAsync(retry, operations)).Outcome);
        Assert.IsFalse(File.Exists(backupPath));
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
    }

    [TestMethod]
    public async Task SuccessfulSwitchCommitsAndRemovesJournal()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate);
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(new ConfigurationSwitchJournalStore(paths));

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.Committed, result.Outcome);
            Assert.AreEqual(candidate.Id, operations.CurrentConfigurationId);
            Assert.IsTrue(operations.Applied);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
            Assert.IsTrue(operations.Stages.Contains(ConfigurationSwitchStage.CandidateValidated));
            Assert.AreEqual(ConfigurationSwitchStage.Committed, result.Stage);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task FailedSwitchRollsBackAndRemovesJournal()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate) { FailApply = true };
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(new ConfigurationSwitchJournalStore(paths));

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.NetworkRule, candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.RolledBack, result.Outcome);
            Assert.AreEqual(ErrorCode.ConfigurationSwitchFailed, result.ErrorCode);
            Assert.AreEqual("old", operations.CurrentConfigurationId);
            Assert.IsTrue(operations.RolledBack);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task RollingBackJournalWriteFailureStillRunsRollbackAndKeepsRecoveryJournal()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate)
        {
            FailApply = true,
            JournalPathToLockOnApply = paths.ConfigurationSwitchJournalFile
        };
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(journalStore);

        ConfigurationSwitchResult result;
        try
        {
            result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, candidate.Id),
                operations);
        }
        finally
        {
            if (operations.JournalBlocker is not null)
            {
                await operations.JournalBlocker.DisposeAsync();
            }
        }

        Assert.IsTrue(operations.RolledBack, "Journal persistence failure must not skip resource rollback.");
        Assert.AreEqual(ConfigurationSwitchOutcome.RollbackFailed, result.Outcome);
        Assert.AreEqual(ErrorCode.ConfigurationSwitchRollbackFailed, result.ErrorCode);
        Assert.AreEqual("candidate failed", result.Failure?.Message);
        Assert.IsNotNull(result.RollbackFailure);

        ConfigurationSwitchJournalLoadResult loaded = await journalStore.LoadAsync();
        Assert.AreEqual(ConfigurationSwitchStage.RuntimePromoted, loaded.Journal?.Stage);
    }

    [TestMethod]
    public async Task RollbackFailureLeavesJournalAtRollbackFailedStage()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate)
        {
            FailApply = true,
            FailRollback = true
        };
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(new ConfigurationSwitchJournalStore(paths));

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.NetworkDefault, candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.RollbackFailed, result.Outcome);
            Assert.AreEqual(ErrorCode.ConfigurationSwitchRollbackFailed, result.ErrorCode);
            Assert.IsTrue(File.Exists(paths.ConfigurationSwitchJournalFile));
            ConfigurationSwitchJournalLoadResult loaded =
                await new ConfigurationSwitchJournalStore(paths).LoadAsync();
            Assert.AreEqual(ConfigurationSwitchStage.RollbackFailed, loaded.Journal!.Stage);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task PendingJournalFromAnotherOperationRejectsNewSwitch()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate);
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        await journalStore.SaveAsync(ConfigurationSwitchJournal.Create(
            Guid.NewGuid(),
            ConfigurationSwitchSource.Recovery,
            "old",
            candidate.Id,
            previousCoreWasRunning: false,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Off,
            previousControllerGeneration: 1).WithStage(ConfigurationSwitchStage.RollbackFailed));
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(journalStore);

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.Rejected, result.Outcome);
            Assert.AreEqual(ErrorCode.ConfigurationSwitchRecoveryRequired, result.ErrorCode);
            Assert.IsFalse(operations.Applied);
            Assert.IsTrue(File.Exists(paths.ConfigurationSwitchJournalFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task PreparedJournalForSameOperationPreservesContentBackupId()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate)
        {
            FailApply = true,
            FailRollback = true
        };
        Guid operationId = Guid.NewGuid();
        Guid backupId = Guid.NewGuid();
        ConfigurationSwitchJournalStore journalStore = new ConfigurationSwitchJournalStore(paths);
        await journalStore.SaveAsync(ConfigurationSwitchJournal.Create(
            operationId,
            ConfigurationSwitchSource.SubscriptionRefresh,
            "old",
            candidate.Id,
            previousCoreWasRunning: false,
            previousSystemProxyPreference: false,
            previousSystemProxyState: SystemProxyState.Off,
            previousTunPreference: false,
            previousTunState: TunState.Off,
            previousControllerGeneration: 1)
            .WithContentBackup(backupId));
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(journalStore);

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                new ConfigurationSwitchRequest(
                    operationId,
                    ConfigurationSwitchSource.SubscriptionRefresh,
                    candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.RollbackFailed, result.Outcome);
            ConfigurationSwitchJournalLoadResult loaded = await journalStore.LoadAsync();
            Assert.AreEqual(backupId, loaded.Journal!.ContentBackupId);
            Assert.AreEqual(ConfigurationSwitchStage.RollbackFailed, loaded.Journal.Stage);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task InvalidCandidateDoesNotCreateJournalOrApply()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("new");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate)
        {
            FailValidation = true
        };
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(new ConfigurationSwitchJournalStore(paths));

        try
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                coordinator.ExecuteAsync(
                    ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, candidate.Id),
                    operations));

            Assert.IsFalse(operations.Applied);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task SelectingCurrentConfigurationIsNoOp()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationProfile candidate = CreateProfile("old");
        FakeSwitchOperations operations = new FakeSwitchOperations(candidate);
        await using ConfigurationSwitchCoordinator coordinator =
            new ConfigurationSwitchCoordinator(new ConfigurationSwitchJournalStore(paths));

        try
        {
            ConfigurationSwitchResult result = await coordinator.ExecuteAsync(
                ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, candidate.Id),
                operations);

            Assert.AreEqual(ConfigurationSwitchOutcome.NoOp, result.Outcome);
            Assert.IsFalse(operations.Applied);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static string CreateRoot() =>
        Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ConfigurationProfile CreateProfile(string id) =>
        new(id, id, $"{id}.yaml", null, null, false);

    private sealed class FakeSwitchOperations : IConfigurationSwitchOperations
    {
        private readonly ConfigurationProfile _candidate;

        public FakeSwitchOperations(ConfigurationProfile candidate)
        {
            _candidate = candidate;
        }

        public string? CurrentConfigurationId { get; private set; } = "old";

        public bool Applied { get; private set; }

        public bool RolledBack { get; private set; }

        public bool FailApply { get; init; }

        public bool FailRollback { get; init; }

        public bool FailValidation { get; init; }

        public string? JournalPathToLockOnApply { get; init; }

        public FileStream? JournalBlocker { get; private set; }

        public List<ConfigurationSwitchStage> Stages { get; } = [];

        public Task<ConfigurationProfile?> ResolveCandidateAsync(
            string id,
            CancellationToken cancellationToken) =>
            Task.FromResult<ConfigurationProfile?>(
                string.Equals(id, _candidate.Id, StringComparison.OrdinalIgnoreCase)
                    ? _candidate
                    : null);

        public Task ValidateCandidateAsync(
            ConfigurationProfile candidate,
            CancellationToken cancellationToken)
        {
            if (FailValidation)
            {
                throw new InvalidDataException("candidate rejected");
            }

            return Task.CompletedTask;
        }

        public Task<ConfigurationSwitchRuntimeState> CaptureStateAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult(new ConfigurationSwitchRuntimeState(
                "old",
                false,
                false,
                SystemProxyState.Off,
                false,
                TunState.Off,
                4));

        public async Task ApplyAsync(
            ConfigurationSwitchContext context,
            CancellationToken cancellationToken)
        {
            Applied = true;
            Stages.Add(context.Journal.Stage);
            await context.SetStageAsync(ConfigurationSwitchStage.RuntimePromoted, cancellationToken);
            if (JournalPathToLockOnApply is not null)
            {
                JournalBlocker = new FileStream(JournalPathToLockOnApply, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            if (FailApply)
            {
                throw new InvalidOperationException("candidate failed");
            }

            CurrentConfigurationId = _candidate.Id;
        }

        public async Task RollbackAsync(
            ConfigurationSwitchContext context,
            Exception failure,
            CancellationToken cancellationToken)
        {
            if (FailRollback)
            {
                throw new InvalidOperationException("rollback failed");
            }

            RolledBack = true;
            CurrentConfigurationId = context.PreviousState.ActiveConfigurationId;
            await Task.CompletedTask;
        }
    }
}
