using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeSubscriptionSwitchTests
{
    private static readonly string[] SelectionThenClose = ["select", "close"];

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
}
