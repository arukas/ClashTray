using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeSubscriptionSwitchTests
{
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
}
