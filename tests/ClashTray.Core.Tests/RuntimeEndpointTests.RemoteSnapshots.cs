using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeEndpointTests
{
    [TestMethod]
    public async Task RuntimePublishesRemoteSessionStateAndDisconnectsStaleMetadata()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            null,
            null,
            null,
            null,
            connector,
            (_, cancellationToken) => Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
        List<EndpointSessionState> publishedStates = [];
        TaskCompletionSource<AppSnapshot> refreshed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.Endpoint.Id == remote.Id)
            {
                publishedStates.Add(snapshot.ActiveController.State);
                if (snapshot.ActiveController.Status?.Mode == ProxyMode.Global)
                {
                    refreshed.TrySetResult(snapshot);
                }
            }
        };

        EndpointSession? session = await runtime.SelectEndpointAsync(remote.Id);
        AppSnapshot remoteSnapshot = await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsNotNull(session);
        Assert.AreEqual(CoreState.Missing, runtime.AppSnapshot.LocalDevice.CoreState);
        Assert.AreEqual(remote.Id, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Connected, runtime.AppSnapshot.ActiveController.State);
        Assert.AreEqual(EndpointCapabilityDefaults.Remote, runtime.AppSnapshot.ActiveController.Capabilities);
        Assert.AreEqual(ProxyMode.Global, remoteSnapshot.ActiveController.Status?.Mode);
        Assert.AreEqual(11, remoteSnapshot.ActiveController.Status?.UploadBytes);
        Assert.AreEqual(22, remoteSnapshot.ActiveController.Status?.MemoryBytes);
        Assert.AreEqual(1, remoteSnapshot.ActiveController.ProxyGroups.Count);
        CollectionAssert.Contains(publishedStates, EndpointSessionState.Connecting);
        CollectionAssert.Contains(publishedStates, EndpointSessionState.Connected);

        TaskCompletionSource<AppSnapshot> republished = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.Status?.UploadBytes == 21)
            {
                republished.TrySetResult(snapshot);
            }
        };
        connector.SetTraffic(21, 22);
        AppSnapshot updatedSnapshot = await republished.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(21, updatedSnapshot.ActiveController.Status?.UploadBytes);

        TaskCompletionSource<AppSnapshot> modeChanged = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.Status?.Mode == ProxyMode.Direct)
            {
                modeChanged.TrySetResult(snapshot);
            }
        };
        await runtime.SetModeAsync(ProxyMode.Direct);
        AppSnapshot modeSnapshot = await modeChanged.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(ProxyMode.Direct, modeSnapshot.ActiveController.Status?.Mode);
        Assert.AreEqual(1, connector.ModePatchCount);
        foreach (ProxyMode trayMode in Enum.GetValues<ProxyMode>())
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => runtime.SetLocalModeAsync(trayMode));
            Assert.AreEqual(1, connector.ModePatchCount, trayMode.ToString());
            Assert.AreEqual(ProxyMode.Direct, runtime.AppSnapshot.ActiveController.Status?.Mode);
        }

        TaskCompletionSource<AppSnapshot> proxyChanged = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.ProxyGroups
                .FirstOrDefault(item => item.Name == "Auto")
                ?.Current == "backup")
            {
                proxyChanged.TrySetResult(snapshot);
            }
        };
        await runtime.SelectProxyAsync("Auto", "backup");
        AppSnapshot proxySnapshot = await proxyChanged.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(
            "backup",
            proxySnapshot.ActiveController.ProxyGroups
                .Single(item => item.Name == "Auto")
                .Current);
        Assert.AreEqual(1, connector.ProxySelectionCount);

        IReadOnlyDictionary<string, int?> groupDelays =
            await runtime.TestProxyGroupDelayAsync("Auto");
        Assert.AreEqual(123, groupDelays["node"]);
        Assert.AreEqual(456, groupDelays["backup"]);
        Assert.AreEqual(1, connector.DelayRequestCount);

        int? nodeDelay = await runtime.TestProxyDelayAsync("backup");
        Assert.AreEqual(123, nodeDelay);
        Assert.AreEqual(2, connector.DelayRequestCount);

        Assert.AreEqual(2, runtime.AppSnapshot.ActiveController.Connections.Count);
        await runtime.CloseConnectionAsync("c1");
        Assert.AreEqual(1, runtime.AppSnapshot.ActiveController.Connections.Count);
        Assert.AreEqual(1, connector.SingleConnectionCloseCount);

        await runtime.CloseAllConnectionsAsync();
        Assert.AreEqual(0, runtime.AppSnapshot.ActiveController.Connections.Count);
        Assert.AreEqual(1, connector.CloseAllConnectionsCount);

        await runtime.RefreshProviderAsync("RemoteProxy", rules: false);
        Assert.AreEqual(1, connector.ProxyProviderRefreshCount);
        await runtime.RefreshProviderAsync("RemoteRules", rules: true);
        Assert.AreEqual(1, connector.RuleProviderRefreshCount);

        await runtime.ClearFakeIpCacheAsync();
        Assert.AreEqual(1, connector.FakeIpCacheClearCount);
        await runtime.ClearDnsCacheAsync();
        Assert.AreEqual(1, connector.DnsCacheClearCount);

        await runtime.UpdateGeoAsync();
        Assert.AreEqual(1, connector.GeoUpdateCount);

        await runtime.UpdateRemoteEndpointAsync(
            remote.Id,
            remote with
            {
                DisplayName = "Office renamed",
                BaseUri = new Uri("https://new-office.example.test")
            },
            secret: null,
            customCaCertificate: null,
            insecureHttpAcknowledgedAtUtc: null);

        Assert.AreEqual(EndpointId.Local, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Disconnected, runtime.EndpointSessionStatus.State);
        Assert.ThrowsExactly<ObjectDisposedException>(() => session!.BuildWebSocketUri("/logs"));
    }

    [TestMethod]
    public async Task RemotePageChangesPublishOnlyRequestedListsAndRequireFreshMetricsToRecover()
    {
        await using TestFixtureDirectory fixture = new();
        System.Collections.Concurrent.ConcurrentQueue<string> requests = new();
        StaticConnector connector = new()
        {
            BeforeResponse = (request, _) =>
            {
                requests.Enqueue(request.RequestUri!.AbsolutePath);
                return Task.CompletedTask;
            }
        };
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            new AppPaths(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program")),
            endpointSessionConnector: connector, remoteRefreshDelayAsync: (_, token) => Task.Delay(Timeout.Infinite, token),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        await SelectOfficeAsync(runtime);
        long upload = 100;
        foreach (ControllerPanelPage page in Enum.GetValues<ControllerPanelPage>())
        {
            runtime.SetPanelRefreshContext(true, page);
            connector.SetTraffic(++upload, upload + 1);
            requests.Clear();
            await runtime.RefreshPanelDataAsync();
            Assert.AreEqual(upload, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);
            Assert.IsTrue(requests.Contains("/connections"));
            Assert.AreEqual(page == ControllerPanelPage.Proxy, requests.Contains("/proxies"));
            Assert.AreEqual(page == ControllerPanelPage.Rules, requests.Contains("/rules"));
            bool providers = page is ControllerPanelPage.Proxy or ControllerPanelPage.Rules or ControllerPanelPage.Settings;
            Assert.AreEqual(providers, requests.Contains("/providers/proxies"));
            Assert.AreEqual(providers, requests.Contains("/providers/rules"));

            DateTimeOffset? confirmed = runtime.AppSnapshot.ActiveController.LastConfirmedAt;
            connector.FailTraffic = true;
            await runtime.RefreshPanelDataAsync();
            Assert.AreEqual(EndpointSessionState.Reconnecting, runtime.AppSnapshot.ActiveController.State);
            Assert.AreEqual(confirmed, runtime.AppSnapshot.ActiveController.LastConfirmedAt);
            Assert.AreEqual(upload, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SetModeAsync(ProxyMode.Direct));
            Assert.AreEqual(0, connector.ModePatchCount);
            connector.FailTraffic = false;
            connector.SetTraffic(++upload, upload + 1);
            await runtime.RefreshPanelDataAsync();
            Assert.AreEqual(EndpointSessionState.Connected, runtime.AppSnapshot.ActiveController.State);
            Assert.AreEqual(upload, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);
            Assert.AreEqual(ErrorCode.None, runtime.AppSnapshot.ActiveController.ErrorCode);
        }
    }

    [TestMethod]
    public async Task RuntimeRefreshesActiveRemoteSnapshotOnDemand()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            null,
            null,
            null,
            null,
            connector,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
        await runtime.SelectEndpointAsync(remote.Id);
        Assert.AreEqual(11, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);

        connector.SetTraffic(31, 32);
        await runtime.RefreshDataAsync();

        Assert.AreEqual(31, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);
        Assert.AreEqual(32, runtime.AppSnapshot.ActiveController.Status?.DownloadBytes);
    }

    [TestMethod]
    public async Task RemoteSnapshotMarksPartialRefreshAsReconnectingAndRecovers()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            null,
            null,
            null,
            null,
            connector,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
        await runtime.SelectEndpointAsync(remote.Id);

        AppSnapshot confirmed = runtime.AppSnapshot;
        Assert.AreEqual(EndpointSessionState.Connected, confirmed.ActiveController.State);
        Assert.AreEqual(ErrorCode.None, confirmed.ActiveController.ErrorCode);
        DateTimeOffset confirmedAt = confirmed.ActiveController.LastConfirmedAt!.Value;

        connector.FailTraffic = true;
        await runtime.RefreshDataAsync();

        AppSnapshot stale = runtime.AppSnapshot;
        Assert.AreEqual(EndpointSessionState.Reconnecting, stale.ActiveController.State);
        Assert.AreEqual(confirmedAt, stale.ActiveController.LastConfirmedAt);
        Assert.IsFalse(string.IsNullOrWhiteSpace(stale.ActiveController.ErrorMessage));
        Assert.AreEqual(ErrorCode.EndpointStaleResult, stale.ActiveController.ErrorCode);

        Func<Task>[] commands =
        [
            () => runtime.SetModeAsync(ProxyMode.Rule),
            () => runtime.SelectProxyAsync("Auto", "backup"),
            () => runtime.TestProxyDelayAsync("backup"),
            () => runtime.RefreshProviderAsync("RemoteProxy", rules: false),
            () => runtime.CloseAllConnectionsAsync()
        ];
        foreach (Func<Task> command in commands)
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(command);
        }
        Assert.AreEqual(0, connector.ModePatchCount + connector.ProxySelectionCount + connector.DelayRequestCount
            + connector.ProxyProviderRefreshCount + connector.CloseAllConnectionsCount);

        connector.FailTraffic = false;
        await runtime.RefreshDataAsync();

        AppSnapshot recovered = runtime.AppSnapshot;
        Assert.AreEqual(EndpointSessionState.Connected, recovered.ActiveController.State);
        Assert.IsNull(recovered.ActiveController.ErrorMessage);
        Assert.AreEqual(ErrorCode.None, recovered.ActiveController.ErrorCode);
        Assert.IsNotNull(recovered.ActiveController.LastConfirmedAt);
    }

    [TestMethod]
    public async Task AdmittedModeWriteCannotConfirmAnUnrelatedTrafficFailure()
    {
        await using TestFixtureDirectory fixture = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            BeforeResponse = async (request, token) =>
            {
                if (request.Method != HttpMethod.Patch) { return; }
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using ClashTrayRuntime runtime = CreateRemoteRuntime(fixture.Root, connector);
        await SelectOfficeAsync(runtime);
        DateTimeOffset? confirmedAt = runtime.AppSnapshot.ActiveController.LastConfirmedAt;
        Task change = runtime.SetModeAsync(ProxyMode.Direct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            connector.FailTraffic = true;
            await runtime.RefreshDataAsync();
            Assert.AreEqual(EndpointSessionState.Reconnecting, runtime.AppSnapshot.ActiveController.State);
        }
        finally
        {
            release.TrySetResult();
            await change.WaitAsync(TimeSpan.FromSeconds(5));
        }
        ControllerSessionSnapshot controller = runtime.AppSnapshot.ActiveController;
        Assert.AreEqual(ProxyMode.Direct, controller.Status?.Mode);
        Assert.AreEqual(EndpointSessionState.Reconnecting, controller.State);
        Assert.AreEqual(confirmedAt, controller.LastConfirmedAt);
    }

    [TestMethod]
    public async Task HiddenRemotePollRechecksFailedMetricsWithoutReloadingHealthyLists()
    {
        await using TestFixtureDirectory fixture = new();
        using SemaphoreSlim ticks = new(0);
        System.Collections.Concurrent.ConcurrentQueue<string> paths = new();
        StaticConnector connector = new()
        {
            FailTraffic = true,
            BeforeResponse = (request, _) =>
            {
                paths.Enqueue(request.RequestUri!.AbsolutePath);
                return Task.CompletedTask;
            }
        };
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            new AppPaths(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service")),
            endpointSessionConnector: connector, remoteRefreshDelayAsync: (_, token) => ticks.WaitAsync(token),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        runtime.SetPanelRefreshContext(false, ControllerPanelPage.Proxy);
        await SelectOfficeAsync(runtime);
        Assert.AreEqual(EndpointSessionState.Reconnecting, runtime.AppSnapshot.ActiveController.State);
        TaskCompletionSource polled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, _) => polled.TrySetResult();
        paths.Clear();
        connector.FailTraffic = false;
        ticks.Release();
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(EndpointSessionState.Connected, runtime.AppSnapshot.ActiveController.State);
        Assert.IsTrue(paths.Contains("/traffic"));
        Assert.IsFalse(paths.Any(path => path is "/rules" or "/connections" or "/proxies"));
    }

    [TestMethod]
    public async Task ValidButDifferentRemoteReadbackReportsTheActualStateAndRejectsTheIntent()
    {
        await using TestFixtureDirectory fixture = new();
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = CreateRemoteRuntime(fixture.Root, connector);
        await SelectOfficeAsync(runtime);
        foreach (ProxyMode requested in Enum.GetValues<ProxyMode>())
        {
            foreach (ProxyMode observed in Enum.GetValues<ProxyMode>().Where(mode => mode != requested))
            {
                connector.ModeOverride = observed.ToString();
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SetModeAsync(requested));
                Assert.AreEqual(observed, runtime.AppSnapshot.ActiveController.Status?.Mode);
            }
        }
        connector.ProxyOverride = "node";
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SelectProxyAsync("Auto", "backup"));
        Assert.AreEqual("node", runtime.AppSnapshot.ActiveController.ProxyGroups.Single().Current);
        Assert.AreEqual(0, connector.CloseAllConnectionsCount);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("unrecognized")]
    public async Task MissingModeInMutationReadbackCannotConfirmTheWrite(string invalidMode)
    {
        await using TestFixtureDirectory fixture = new();
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = CreateRemoteRuntime(fixture.Root, connector);
        await SelectOfficeAsync(runtime);
        connector.ModeOverride = invalidMode;
        DateTimeOffset? confirmedAt = runtime.AppSnapshot.ActiveController.LastConfirmedAt;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SetModeAsync(ProxyMode.Direct));
        Assert.AreEqual(ProxyMode.Global, runtime.AppSnapshot.ActiveController.Status?.Mode);
        Assert.AreEqual(EndpointSessionState.Reconnecting, runtime.AppSnapshot.ActiveController.State);
        await runtime.RefreshDataAsync();
        Assert.AreEqual(EndpointSessionState.Reconnecting, runtime.AppSnapshot.ActiveController.State);
        Assert.AreEqual(confirmedAt, runtime.AppSnapshot.ActiveController.LastConfirmedAt);
        connector.ModeOverride = null;
        await runtime.RefreshDataAsync();
        Assert.AreEqual(EndpointSessionState.Connected, runtime.AppSnapshot.ActiveController.State);
        Assert.AreEqual(ProxyMode.Direct, runtime.AppSnapshot.ActiveController.Status?.Mode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClearingRemoteLogsPreservesLocalLogsAndSuppressesLateHistory(bool clearBeforeHistory)
    {
        await using TestFixtureDirectory fixture = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            History = """[{"type":"info","payload":"finite history"}]""",
            BeforeResponse = async (request, token) =>
            {
                if (request.RequestUri?.AbsolutePath != "/logs") { return; }
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        using RuntimeControllerHandler local = new() { FailMetrics = true };
        using HttpClient client = new(local);
        await using ClashTrayRuntime runtime = CreateRemoteRuntime(fixture.Root, connector);
        runtime.AttachControllerForTesting(new MihomoApiClient(client, new Uri("http://127.0.0.1:9090"), ""), false);
        await runtime.RefreshControllerDataForTestingAsync();
        LogEntry[] localMessages = runtime.Snapshot.Logs.ToArray();
        Assert.IsTrue(localMessages.Length > 0);
        EndpointCommandTarget localTarget = new(EndpointId.Local, runtime.AppSnapshot.ActiveController.Generation);
        await SelectOfficeAsync(runtime);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ControllerSessionSnapshot selected = runtime.AppSnapshot.ActiveController;
        Assert.AreEqual(EndpointSessionState.Connected, selected.State);
        runtime.ClearLogs(localTarget);
        TaskCompletionSource published = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (clearBeforeHistory) { runtime.ClearLogs(); }
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.Endpoint.Id == new EndpointId("office")
                && (clearBeforeHistory || snapshot.ActiveController.Logs.Any(log => log.Message == "finite history")))
            {
                published.TrySetResult();
            }
        };
        release.TrySetResult();
        await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!clearBeforeHistory)
        {
            runtime.ClearLogs(new EndpointCommandTarget(selected.Endpoint.Id, selected.Generation - 1));
            Assert.AreEqual("finite history", runtime.AppSnapshot.ActiveController.Logs.Single().Message);
            runtime.ClearLogs();
        }
        Assert.AreEqual(0, runtime.AppSnapshot.ActiveController.Logs.Count);
        CollectionAssert.AreEqual(localMessages, runtime.Snapshot.Logs.ToArray());
    }

    private static ClashTrayRuntime CreateRemoteRuntime(string root, StaticConnector connector) =>
        RuntimeTestBuilder.Create(new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "service")),
            endpointSessionConnector: connector,
            remoteRefreshDelayAsync: (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);

    private static async Task SelectOfficeAsync(ClashTrayRuntime runtime)
    {
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(new EndpointId("office"),
            "Office", new Uri("https://office.example.test"));
        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
        await runtime.SelectEndpointAsync(remote.Id);
    }

    [TestMethod]
    public async Task ActiveRemoteLogStreamIsCancelledWhenEndpointChanges()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        StaticConnector connector = new();
        TaskCompletionSource<bool> streamStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> streamCancelled = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        async Task RunRemoteLogStreamAsync(
            EndpointSession session,
            EndpointSessionStatusEventArgs status,
            CancellationToken cancellationToken)
        {
            Assert.IsNotNull(session);
            Assert.AreEqual(new EndpointId("office"), status.Endpoint.Id);
            streamStarted.TrySetResult(true);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                streamCancelled.TrySetResult(true);
            }
        }

        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            null,
            null,
            null,
            null,
            connector,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken),
            RunRemoteLogStreamAsync);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
        await runtime.SelectEndpointAsync(remote.Id);
        await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await runtime.SelectEndpointAsync(EndpointId.Local);
        await streamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(EndpointId.Local, runtime.EndpointSessionStatus.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Disconnected, runtime.EndpointSessionStatus.State);
    }
}
