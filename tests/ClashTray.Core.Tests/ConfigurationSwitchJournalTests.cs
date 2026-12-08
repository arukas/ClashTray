using System.Text.Json.Nodes;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ConfigurationSwitchJournalTests
{
    [TestMethod]
    public async Task JournalRoundTripsAndClearsAtomically()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationSwitchJournalStore store = new ConfigurationSwitchJournalStore(paths);
        ConfigurationSwitchJournal expected = ConfigurationSwitchJournal.Create(
            ConfigurationSwitchSource.Manual,
            "old",
            "new",
            previousCoreWasRunning: true,
            previousSystemProxyPreference: true,
            SystemProxyState.On,
            previousTunPreference: false,
            TunState.Off,
            previousControllerGeneration: 12).WithStage(ConfigurationSwitchStage.RuntimePromoted);

        try
        {
            await store.SaveAsync(expected);

            ConfigurationSwitchJournalLoadResult loaded = await store.LoadAsync();

            Assert.IsNotNull(loaded.Journal);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.IsNull(loaded.Message);
            Assert.AreEqual(expected, loaded.Journal);

            await store.ClearAsync();

            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
            Assert.IsNull((await store.LoadAsync()).Journal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [DataRow(2, false, false)]
    [DataRow(2, true, false)]
    [DataRow(1, true, false)]
    [DataRow(1, true, true)]
    public async Task FutureRecoveryRecordsKeepTheirOriginalBytesAndBlockNewSwitches(int schema, bool unknownStage, bool numericStage)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        ConfigurationSwitchJournalStore store = new(paths);
        ConfigurationSwitchJournal original = ConfigurationSwitchJournal.Create(ConfigurationSwitchSource.Manual, "old", "candidate",
            false, false, SystemProxyState.Off, false, TunState.Off, 0);
        await store.SaveAsync(original);
        JsonObject record = JsonNode.Parse(await File.ReadAllBytesAsync(paths.ConfigurationSwitchJournalFile))!.AsObject();
        record["schemaVersion"] = schema;
        if (unknownStage) { record["stage"] = numericStage ? JsonValue.Create(214) : JsonValue.Create("FutureStage"); }
        await File.WriteAllTextAsync(paths.ConfigurationSwitchJournalFile, record.ToJsonString());
        byte[] originalBytes = await File.ReadAllBytesAsync(paths.ConfigurationSwitchJournalFile);

        for (int replay = 0; replay < 2; replay++)
        {
            ConfigurationSwitchJournalLoadResult pending = await store.LoadPendingAsync(CancellationToken.None);
            Assert.IsNotNull(pending.Message);
            Assert.IsFalse(pending.WasQuarantined);
            Assert.IsNull(pending.Journal);
            CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(paths.ConfigurationSwitchJournalFile));
        }
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        InvalidOperationException rejected = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SetActiveConfigurationAsync("candidate"));
        StringAssert.Contains(rejected.Message, "恢复", StringComparison.Ordinal);
        CollectionAssert.AreEqual(originalBytes, await File.ReadAllBytesAsync(paths.ConfigurationSwitchJournalFile));
        Assert.IsEmpty(Directory.GetFiles(paths.LocalRoot, "*.corrupt-*"));
    }

    [TestMethod]
    public async Task CorruptJournalIsQuarantinedWithoutBlockingLocalStorage()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationSwitchJournalStore store = new ConfigurationSwitchJournalStore(paths);

        try
        {
            await File.WriteAllTextAsync(paths.ConfigurationSwitchJournalFile, "{ not valid json");

            ConfigurationSwitchJournalLoadResult result = await store.LoadAsync();

            Assert.IsNull(result.Journal);
            Assert.IsTrue(result.WasQuarantined);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
            Assert.AreEqual(
                1,
                Directory.EnumerateFiles(paths.LocalRoot, "configuration-switch-journal.json.corrupt-*").Count());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
