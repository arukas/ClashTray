using ClashTray.Contracts;
using ClashTray.Testing;
using System.Text.Json.Nodes;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class NetworkRuleStoreTests
{
    [TestMethod]
    public async Task RoundTripProtectsSsidAndPreservesRuleValues()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new NetworkRuleStore(paths);
        NetworkSwitchRuleSet expected = new(
            true,
            "fallback",
            [
                new NetworkSwitchRule("home-rule", "Home WiFi", "home"),
                new NetworkSwitchRule("office-rule", "Office WiFi", "office", false)
            ]);

        try
        {
            await store.SaveAsync(expected);
            string persisted = await File.ReadAllTextAsync(paths.NetworkRulesFile);
            NetworkRuleStoreLoadResult loaded = await store.LoadAsync();

            Assert.IsFalse(persisted.Contains("Home WiFi", StringComparison.Ordinal));
            Assert.IsFalse(persisted.Contains("Office WiFi", StringComparison.Ordinal));
            Assert.AreEqual(NetworkRuleStoreLoadStatus.Loaded, loaded.Status);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.AreEqual(expected.AutomaticSwitchingEnabled, loaded.Rules.AutomaticSwitchingEnabled);
            Assert.AreEqual(expected.DefaultConfigurationId, loaded.Rules.DefaultConfigurationId);
            CollectionAssert.AreEqual(expected.Rules.ToArray(), loaded.Rules.Rules.ToArray());
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task ExactDuplicateEnabledSsidIsRejectedButCaseVariantRemainsDistinct()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new NetworkRuleStore(paths);

        try
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(new NetworkSwitchRuleSet(
                true,
                null,
                [
                    new NetworkSwitchRule("first", "Home", "one"),
                    new NetworkSwitchRule("second", "Home", "two")
                ])));

            await store.SaveAsync(new NetworkSwitchRuleSet(
                true,
                null,
                [
                    new NetworkSwitchRule("upper", "Home", "one"),
                    new NetworkSwitchRule("lower", "home", "two")
                ]));
            NetworkRuleStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(2, loaded.Rules.Rules.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CorruptStoreIsQuarantinedAndAutomaticSwitchingDefaultsOff()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.NetworkRulesFile, "{not-json");
        NetworkRuleStore store = new NetworkRuleStore(paths);

        try
        {
            NetworkRuleStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(NetworkRuleStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.IsFalse(loaded.Rules.AutomaticSwitchingEnabled);
            Assert.IsFalse(File.Exists(paths.NetworkRulesFile));
            Assert.AreEqual(
                1,
                Directory.GetFiles(paths.LocalRoot, "network-rules.json.corrupt-*").Length);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task InvalidProtectedSsidIsQuarantinedWithoutLeakingPlaintext()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.NetworkRulesFile,
            "{\"schemaVersion\":1,\"automaticSwitchingEnabled\":true,\"rules\":[{\"ruleId\":\"rule\",\"protectedSsid\":\"not-base64\",\"configurationId\":\"home\",\"enabled\":true}]}" );
        NetworkRuleStore store = new NetworkRuleStore(paths);

        try
        {
            NetworkRuleStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(NetworkRuleStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.IsFalse(loaded.Rules.AutomaticSwitchingEnabled);
            Assert.IsFalse(loaded.Message!.Contains("not-base64", StringComparison.Ordinal));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task OversizedRuleIdentifiersAndTargetsAreRejectedBeforeWriting()
    {
        string root = CreateRoot();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        NetworkRuleStore store = new NetworkRuleStore(paths);

        try
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(new NetworkSwitchRuleSet(
                true,
                new string('d', 129),
                [new NetworkSwitchRule("rule", "Home", "home")])));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(new NetworkSwitchRuleSet(
                true,
                null,
                [new NetworkSwitchRule(new string('r', 129), "Home", "home")])));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(new NetworkSwitchRuleSet(
                true,
                null,
                [new NetworkSwitchRule("rule", "Home", new string('c', 129))])));

            Assert.IsFalse(File.Exists(paths.NetworkRulesFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task EveryNullRowIsQuarantinedAndRulesCanBeSavedAgainWithoutRestart()
    {
        for (int mask = 1; mask < 8; mask++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
            NetworkRuleStore store = new(paths);
            NetworkSwitchRuleSet valid = new(true, "fallback", [
                new("one", "Home", "first"), new("two", "Office", "second"), new("three", "Guest", "third")]);
            await store.SaveAsync(valid);
            JsonNode file = JsonNode.Parse(await File.ReadAllTextAsync(paths.NetworkRulesFile))!;
            JsonArray rows = file["rules"]!.AsArray();
            for (int index = 0; index < rows.Count; index++)
            {
                if ((mask & (1 << index)) != 0) { rows[index] = null; }
            }
            string corrupt = file.ToJsonString();
            await File.WriteAllTextAsync(paths.NetworkRulesFile, corrupt);
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();
            Assert.IsFalse(runtime.NetworkSwitchRules.AutomaticSwitchingEnabled);
            string[] backups = Directory.GetFiles(paths.LocalRoot, "network-rules.json.corrupt-*");
            Assert.AreEqual(1, backups.Length, $"mask={mask}");
            Assert.AreEqual(corrupt, await File.ReadAllTextAsync(backups[0]));
            await runtime.UpdateNetworkSwitchRulesAsync(valid);
            Assert.AreEqual(3, (await store.LoadAsync()).Rules.Rules.Count);
            Assert.AreEqual(3, runtime.NetworkSwitchRules.Rules.Count);
        }
    }

    [TestMethod]
    public async Task MissingUnreadableAndCanceledReadsRemainDistinct()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        NetworkRuleStore store = new(paths);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.LoadAsync(canceled.Token));
        Assert.AreEqual(NetworkRuleStoreLoadStatus.FirstRun, (await store.LoadAsync()).Status);

        Directory.CreateDirectory(paths.NetworkRulesFile);
        Assert.AreEqual(NetworkRuleStoreLoadStatus.ReadFailed, (await store.LoadAsync()).Status);
        Assert.IsTrue(Directory.Exists(paths.NetworkRulesFile));
        Directory.Delete(paths.NetworkRulesFile);
        await store.SaveAsync(new(false, null, []));
        using FileStream held = File.Open(paths.NetworkRulesFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.AreEqual(NetworkRuleStoreLoadStatus.ReadFailed, (await store.LoadAsync()).Status);
        Assert.IsEmpty(Directory.GetFiles(paths.LocalRoot, "network-rules.json.corrupt-*"));
    }

    [TestMethod]
    public async Task EveryRuleFieldBoundaryRoundTripsOrPreservesThePreviouslyAcceptedFile()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        NetworkRuleStore store = new(paths);
        await store.SaveAsync(new(false, null, []));
        foreach (string field in new[] { "default", "rule", "ssid", "target", "count" })
        {
            int limit = field == "ssid" ? 256 : 128;
            foreach (int size in new[] { 0, 1, limit - 1, limit, limit + 1 })
            {
                string value = new('网', size);
                NetworkSwitchRule row = new(field == "rule" ? value : "id", field == "ssid" ? value : "Sample",
                    field == "target" ? value : "profile");
                NetworkSwitchRuleSet candidate = new(true, field == "default" ? value : null, field == "count"
                    ? Enumerable.Range(0, size).Select(i => row with { RuleId = $"rule{i}", Ssid = $"Network{i}" }).ToArray()
                    : [row]);
                byte[] before = await File.ReadAllBytesAsync(paths.NetworkRulesFile);
                if (size > limit || (size == 0 && field != "count"))
                {
                    await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(candidate), $"{field}={size}");
                    CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(paths.NetworkRulesFile));
                }
                else
                {
                    await store.SaveAsync(candidate);
                    NetworkRuleStoreLoadResult loaded = await store.LoadAsync();
                    Assert.AreEqual(NetworkRuleStoreLoadStatus.Loaded, loaded.Status);
                    Assert.AreEqual(candidate.DefaultConfigurationId, loaded.Rules.DefaultConfigurationId);
                    CollectionAssert.AreEqual(candidate.Rules.ToArray(), loaded.Rules.Rules.ToArray(), $"{field}={size}");
                }
            }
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
}
