using ClashTray.Testing;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeNetworkSwitchTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SupersededAutomaticSwitchNeverOverridesTheConfirmedProfile(bool userSelecting)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        ConfigurationStore profiles = new(paths);
        ConfigurationProfile previous = await profiles.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "first.yaml"), "First");
        ConfigurationProfile candidate = await profiles.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "home.yaml"), "Home");
        ConfigurationProfile manual = await profiles.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "manual.yaml"), "Manual");
        SettingsStore store = new(paths);
        await store.SaveAsync(new(ActiveConfigurationId: previous.Id));
        await new NetworkRuleStore(paths).SaveAsync(new(true, null, [new("home", "Home", candidate.Id)]));
        NetworkContextSnapshot first = new(1, DateTimeOffset.UtcNow, NetworkConnectivityKind.WiFi, "Home",
            "sample interface", NetworkPermissionState.Allowed, false, true);
        await using TestNetworkContextSource source = new(first);
        BlockingCandidateValidator validator = new();
        validator.BlockNextValidation();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: store,
            candidateValidator: validator, networkContextSource: source);
        TaskCompletionSource evaluated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource switching = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.SnapshotChanged += (_, snapshot) =>
        {
            NetworkSwitchDecision? decision = snapshot.NetworkSwitch?.LastDecision;
            if (decision is { NetworkRevision: 1, State: NetworkSwitchState.Switching }) { switching.TrySetResult(); }
            if (userSelecting ? decision?.State == NetworkSwitchState.ManualOverride
                : decision is { NetworkRevision: 2 })
            {
                evaluated.TrySetResult();
            }
        };
        await runtime.InitializeAsync();
        Task manualSelection = userSelecting ? runtime.SetActiveConfigurationAsync(manual.Id) : Task.CompletedTask;
        try
        {
            await validator.ValidationEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (userSelecting) { await switching.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            else { source.Publish(first with { Revision = 2, CurrentSsid = "Guest", ObservedAtUtc = DateTimeOffset.UtcNow }); }
        }
        finally { validator.ReleaseValidation(); }
        await manualSelection.WaitAsync(TimeSpan.FromSeconds(10));
        await evaluated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string expected = userSelecting ? manual.Id : previous.Id;
        Assert.AreEqual(expected, (await store.LoadAsync()).ActiveConfigurationId);
        Assert.AreEqual(expected, runtime.Snapshot.Configurations.Single(profile => profile.IsActive).Id);
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        Assert.AreEqual(userSelecting ? NetworkSwitchReason.ManualOverride : NetworkSwitchReason.NoDefault,
            runtime.Snapshot.NetworkSwitch?.LastDecision?.Reason);
    }

    [TestMethod]
    public async Task EditingTheCallersRuleListAfterSaveCannotChangeConfirmedRules()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        await runtime.InitializeAsync();
        NetworkRuleStore store = new(paths);
        for (int count = 0; count <= 4; count++)
        {
            List<NetworkSwitchRule> editor = Enumerable.Range(0, count)
                .Select(i => new NetworkSwitchRule($"id{i}", $"sample{i}", $"profile{i}")).ToList();
            NetworkSwitchRule[] expected = editor.ToArray();
            await runtime.UpdateNetworkSwitchRulesAsync(new(true, "fallback", editor));
            editor.Clear();
            editor.Add(new("unsaved", "Other", "other"));
            CollectionAssert.AreEqual(expected, runtime.NetworkSwitchRules.Rules.ToArray(), $"count={count}");
            CollectionAssert.AreEqual(expected, (await store.LoadAsync()).Rules.Rules.ToArray());
        }
    }

    [TestMethod]
    public async Task InitializeLoadsNetworkSwitchRulesIntoSnapshotWithoutNetworkSource()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new(paths);
        await store.SaveAsync(new NetworkSwitchRuleSet(
            true,
            "fallback",
            [new NetworkSwitchRule("home-rule", "Home", "home")]));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await runtime.InitializeAsync();

        Assert.IsNotNull(runtime.Snapshot.NetworkSwitch);
        Assert.IsFalse(runtime.Snapshot.NetworkSwitch!.Available);
        Assert.AreEqual(NetworkSwitchState.WaitingForNetwork, runtime.Snapshot.NetworkSwitch.State);
        Assert.IsTrue(runtime.NetworkSwitchRules.AutomaticSwitchingEnabled);
        Assert.AreEqual("fallback", runtime.NetworkSwitchRules.DefaultConfigurationId);
        Assert.AreEqual("Home", runtime.NetworkSwitchRules.Rules[0].Ssid);
    }
}
