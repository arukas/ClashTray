using ClashTray.Testing;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeEndpointTests
{
    [TestMethod]
    public async Task RuntimeExposesLocalAndSavedRemoteEndpointSummaries()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        EndpointCatalogLoadResult saved = await runtime.SaveRemoteEndpointAsync(new EndpointRecord(
            remote,
            SecretReference: "office-secret"));

        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, saved.RemoteStoreStatus);
        Assert.AreEqual(2, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
        Assert.AreEqual(new EndpointId("office"), runtime.Endpoints[1].Id);
        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, runtime.EndpointStoreStatus);
    }

    [TestMethod]
    public async Task RuntimeTestsRemoteEndpointWithoutChangingActiveTarget()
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
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointHandshakeResult result = await runtime.TestRemoteEndpointAsync(remote.Id);

        Assert.AreEqual(EndpointSessionState.Connected, result.State);
        Assert.AreEqual(EndpointId.Local, runtime.EndpointSessionStatus.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Disconnected, runtime.EndpointSessionStatus.State);
        Assert.AreEqual(1, connector.CallCount);
    }

    [TestMethod]
    public async Task RuntimeKeepsLocalEndpointWhenRemoteMetadataIsCorrupt()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.EndpointStoreFile, "{not-json");
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        EndpointCatalogLoadResult loaded = await runtime.LoadEndpointCatalogAsync();

        Assert.AreEqual(EndpointStoreLoadStatus.Recovered, loaded.RemoteStoreStatus);
        Assert.AreEqual(1, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
        Assert.IsFalse(string.IsNullOrWhiteSpace(runtime.EndpointStoreMessage));
    }

    [TestMethod]
    public async Task RuntimeRemovesRemoteEndpointWithoutTouchingLocalTarget()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointRemovalResult result = await runtime.RemoveRemoteEndpointAsync(remote.Id);

        Assert.IsTrue(result.Removed);
        Assert.AreEqual(1, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
    }

    [TestMethod]
    public async Task RuntimeUpdatesRemoteEndpointWithoutChangingItsIdentity()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointCatalogLoadResult updated = await runtime.UpdateRemoteEndpointAsync(
            remote.Id,
            remote with
            {
                DisplayName = "Office renamed",
                BaseUri = new Uri("https://new-office.example.test")
            },
            secret: null,
            customCaCertificate: null,
            insecureHttpAcknowledgedAtUtc: null);

        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, updated.RemoteStoreStatus);
        Assert.AreEqual(2, runtime.Endpoints.Count);
        Assert.AreEqual(new EndpointId("office"), runtime.Endpoints[1].Id);
        Assert.AreEqual("Office renamed", runtime.Endpoints[1].DisplayName);
        Assert.AreEqual("https://new-office.example.test/", runtime.Endpoints[1].BaseUri.AbsoluteUri);
    }

    [TestMethod]
    public async Task RuntimePublishesUnifiedAppSnapshotWhenEndpointCatalogChanges()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        TaskCompletionSource<AppSnapshot> changed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<RuntimeSnapshot> legacyChanged = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) => changed.TrySetResult(snapshot);
        runtime.SnapshotChanged += (_, snapshot) => legacyChanged.TrySetResult(snapshot);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        AppSnapshot published = await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        RuntimeSnapshot publishedLegacy = await legacyChanged.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, published.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, published.ActiveController.Endpoint.Id);
        Assert.AreEqual(EndpointId.Local, published.Endpoints[0].Id);
        Assert.AreEqual(new EndpointId("office"), published.Endpoints[1].Id);
        Assert.AreEqual(EndpointCapabilityDefaults.Local, published.ActiveController.Capabilities);
        Assert.AreEqual(runtime.Snapshot.Core.State, publishedLegacy.Core.State);
    }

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

    [TestMethod]
    public async Task EndpointSelectionDoesNotWaitForLocalControllerMutation()
    {
        for (int completedSelections = 0; completedSelections <= 3; completedSelections++)
        {
            await VerifyLocalMutationReleaseAsync(completedSelections);
        }
    }

    private static async Task VerifyLocalMutationReleaseAsync(int completedSelections)
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using BlockingMutationHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(
            httpClient,
            new Uri("http://127.0.0.1:9090/"),
            string.Empty);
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
        Task? modeChange = null;
        Task<EndpointSession?>? endpointSelection = null;

        try
        {
            await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
            EndpointDescriptor second = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("second"), "Second", new Uri("https://second.example.test"));
            await runtime.SaveRemoteEndpointAsync(new EndpointRecord(second));
            runtime.AttachControllerForTesting(api, usingServiceCore: false);

            modeChange = runtime.SetModeAsync(ProxyMode.Direct);
            await handler.MutationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            endpointSelection = runtime.SelectEndpointAsync(remote.Id);
            await connector.ConnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            EndpointId expected = remote.Id;
            for (int step = 0; step < completedSelections; step++)
            {
                if (step > 0)
                {
                    expected = step == 1 ? second.Id : remote.Id;
                    endpointSelection = runtime.SelectEndpointAsync(expected);
                }
                await endpointSelection.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.AreEqual(expected, runtime.AppSnapshot.ActiveController.Endpoint.Id);
                Assert.AreEqual(ProxyMode.Global, runtime.AppSnapshot.ActiveController.Status?.Mode);
            }
            Assert.IsFalse(modeChange.IsCompleted);
            handler.ReleaseMutation();
            await Task.WhenAll(modeChange, endpointSelection).WaitAsync(TimeSpan.FromSeconds(3));

            Assert.AreEqual(expected, runtime.EndpointSessionStatus.Endpoint.Id);
            Assert.AreEqual(expected, runtime.AppSnapshot.ActiveController.Endpoint.Id);
            Assert.AreEqual(ProxyMode.Global, runtime.AppSnapshot.ActiveController.Status?.Mode);
            Assert.AreEqual(0, connector.ModePatchCount);
        }
        finally
        {
            handler.ReleaseMutation();
            if (modeChange is not null)
            {
                await modeChange.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (endpointSelection is not null)
            {
                await endpointSelection.WaitAsync(TimeSpan.FromSeconds(2));
            }

        }
    }

    [TestMethod]
    public async Task DisconnectEndpointCancelsAnInFlightRemoteSelection()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingConnector connector = new();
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
            new EndpointId("offline"),
            "Offline",
            new Uri("https://offline.example.test"));

        try
        {
            await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));
            Task<EndpointSession?> selection = runtime.SelectEndpointAsync(remote.Id);
            await connector.ConnectEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            await runtime.DisconnectEndpointAsync().WaitAsync(TimeSpan.FromSeconds(2));
            EndpointSession? result = await selection.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.IsNull(result);
            Assert.AreEqual(EndpointId.Local, runtime.EndpointSessionStatus.Endpoint.Id);
            Assert.AreEqual(EndpointSessionState.Disconnected, runtime.EndpointSessionStatus.State);
        }
        finally
        {
            await runtime.DisposeAsync();
            DeleteRoot(root);
        }
    }

    private static string CreateRoot() => Path.Combine(
        Path.GetTempPath(),
        "ClashTrayTests",
        Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("local")]
    [DataRow("office")]
    [DataRow("second")]
    public async Task AlreadyCanceledSelectionPreservesTheActiveRemoteController(string target)
    {
        await using TestFixtureDirectory fixture = new();
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        await using EndpointSession? original = await runtime.SelectEndpointAsync(new("office"));
        Assert.IsNotNull(original);
        EndpointId id = target == "local" ? EndpointId.Local : new(target);
        using CancellationTokenSource canceled = new();
        await canceled.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => runtime.SelectEndpointAsync(id, canceled.Token));
        ControllerSessionSnapshot actual = runtime.AppSnapshot.ActiveController;
        Assert.AreEqual(original.Endpoint.Id, actual.Endpoint.Id);
        Assert.AreEqual(original.Generation, actual.Generation);
        Assert.AreEqual(EndpointSessionState.Connected, actual.State);
        await runtime.SetModeAsync(ProxyMode.Direct);
        Assert.AreEqual(1, connector.CallCount);
        Assert.AreEqual(1, connector.ModePatchCount);
        Assert.AreEqual(ProxyMode.Direct, runtime.AppSnapshot.ActiveController.Status?.Mode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReleasingAnOlderTransportCannotResetANewerControllersData(bool disconnect)
    {
        await using TestFixtureDirectory fixture = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            TransportDisposing = id =>
            {
                if (id.Value != "office") { return; }
                disposing.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(15))) { throw new TimeoutException("Transport disposal was not released."); }
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        await runtime.SelectEndpointAsync(new("office"));
        Task<EndpointSession?> obsolete = Task.Run(() =>
            runtime.SelectEndpointAsync(disconnect ? EndpointId.Local : new("second")));
        EndpointSession? selected;
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            selected = await runtime.SelectEndpointAsync(new("third")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(selected);
            await runtime.SetModeAsync(ProxyMode.Direct);
        }
        finally { release.Set(); }

        EndpointSession? result = await obsolete.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNull(result);
        ControllerSessionSnapshot latest = runtime.AppSnapshot.ActiveController;
        Assert.AreEqual(selected.Generation, latest.Generation);
        Assert.AreEqual(selected.Endpoint.Id, latest.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Connected, latest.State);
        Assert.AreEqual(ProxyMode.Direct, latest.Status?.Mode);
        await runtime.SetModeAsync(ProxyMode.Rule);
        Assert.AreEqual(2, connector.ModePatchCount);
    }

    [TestMethod]
    [DataRow("local")]
    [DataRow("second")]
    public async Task CancelingDuringTransportDisposalEndsOnlyTheCallersWait(string destination)
    {
        await using TestFixtureDirectory fixture = new();
        using ManualResetEventSlim release = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource disposing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource confirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            TransportDisposing = id =>
            {
                if (id.Value != "office") { return; }
                disposing.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(12))) { throw new TimeoutException("Transport disposal was not released."); }
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        await runtime.SelectEndpointAsync(new("office"));
        EndpointId target = new(destination);
        runtime.AppSnapshotChanged += (_, page) =>
        {
            if (page.ActiveController.Endpoint.Id == target && (target == EndpointId.Local
                || page.ActiveController.State == EndpointSessionState.Connected)) { confirmed.TrySetResult(); }
        };
        Task<EndpointSession?> selection = Task.Run(() => runtime.SelectEndpointAsync(target, caller.Token));
        try
        {
            await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await caller.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => selection.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { release.Set(); }
        await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(target, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        if (target != EndpointId.Local)
        {
            await runtime.SetModeAsync(ProxyMode.Direct);
            Assert.AreEqual(ProxyMode.Direct, runtime.AppSnapshot.ActiveController.Status?.Mode);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DelayCoalescesOnlyWithinTheSameEndpointAndGeneration(bool group)
    {
        await using TestFixtureDirectory fixture = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        StaticConnector connector = new()
        {
            BeforeResponse = async (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/delay", StringComparison.Ordinal)
                    && Interlocked.Increment(ref requests) == 1)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        EndpointSession? original = await runtime.SelectEndpointAsync(new("office"));
        Assert.IsNotNull(original);
        EndpointCommandTarget stale = new(original.Endpoint.Id, original.Generation);
        Task<int?> first = Measure();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Task<int?> duplicate = Measure();
        try
        {
            using CancellationTokenSource cancellation = new();
            Task<int?> canceled = Measure(cancellation.Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
            Assert.AreEqual(1, requests);
            foreach (string id in new[] { "second", "office" })
            {
                await runtime.SelectEndpointAsync(new(id));
                Assert.AreEqual(123, await Measure().WaitAsync(TimeSpan.FromSeconds(3)));
            }
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.TestProxyGroupDelayAsync("Auto", stale));
            Assert.AreEqual(3, requests);
        }
        finally { release.TrySetResult(); }
        await AssertStale(first);
        await AssertStale(duplicate);

        async Task<int?> Measure(CancellationToken token = default) => group
            ? (await runtime.TestProxyGroupDelayAsync("Auto", token))["node"]
            : await runtime.TestProxyDelayAsync("backup", token);

        static async Task AssertStale(Task<int?> pending)
        {
            Exception error = await Assert.ThrowsAsync<Exception>(() => pending);
            Assert.IsTrue(error is InvalidOperationException or OperationCanceledException);
        }
    }

    [TestMethod]
    [DataRow(false, 2)]
    [DataRow(false, 5)]
    [DataRow(true, 2)]
    [DataRow(true, 5)]
    public async Task DelayFlightsAreIndependentAcrossRepeatedReturns(bool group, int generations)
    {
        await using TestFixtureDirectory fixture = new();
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using SemaphoreSlim arrivals = new(0);
        int requests = 0;
        StaticConnector connector = new()
        {
            BeforeResponse = async (request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/delay", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref requests);
                    arrivals.Release();
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
                }
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        List<Task<int?>> pending = [];
        try
        {
            for (int i = 0; i < generations; i++)
            {
                await runtime.SelectEndpointAsync(new(i % 2 == 0 ? "office" : "second"));
                pending.Add(Measure());
                Assert.IsTrue(await arrivals.WaitAsync(TimeSpan.FromSeconds(3)));
                pending.Add(Measure());
                using CancellationTokenSource cancellation = new();
                Task<int?> waiter = Measure(cancellation.Token);
                await cancellation.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.AreEqual(i + 1, requests);
            }
        }
        finally { release.TrySetResult(); }
        foreach (Task<int?> stale in pending.Take(pending.Count - 2))
        {
            Exception error = await Assert.ThrowsAsync<Exception>(() => stale.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.IsTrue(error is InvalidOperationException or OperationCanceledException);
        }
        Assert.AreEqual(123, await pending[^2]);
        Assert.AreEqual(123, await pending[^1]);
        Assert.AreEqual(generations, requests);
        Assert.AreEqual(123, await Measure());
        Assert.AreEqual(generations + 1, requests);

        async Task<int?> Measure(CancellationToken token = default) => group
            ? (await runtime.TestProxyGroupDelayAsync("Auto", token))["node"]
            : await runtime.TestProxyDelayAsync("backup", token);
    }

    [TestMethod]
    public async Task SlowPageSubscriberCannotCompleteTheNextSelectionBeforeItsInitialRefresh()
    {
        await using TestFixtureDirectory fixture = new();
        using ManualResetEventSlim release = new();
        TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        runtime.AppSnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.ActiveController.Endpoint.Id.Value == "office" && blocked.TrySetResult())
            {
                if (!release.Wait(TimeSpan.FromSeconds(12))) { throw new TimeoutException("Page subscriber was not released."); }
            }
        };
        Task<EndpointSession?> first = Task.Run(() => runtime.SelectEndpointAsync(new("office")));
        try
        {
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
            EndpointSession? second = await runtime.SelectEndpointAsync(new("second")).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(second);
            Assert.AreEqual(EndpointSessionState.Connected, runtime.AppSnapshot.ActiveController.State);
            Assert.AreEqual(11L, runtime.AppSnapshot.ActiveController.Status?.UploadBytes);
        }
        finally { release.Set(); await first.WaitAsync(TimeSpan.FromSeconds(5)); }
        await runtime.SetModeAsync(ProxyMode.Direct);
        Assert.AreEqual(ProxyMode.Direct, runtime.AppSnapshot.ActiveController.Status?.Mode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirstSnapshotWaitDistinguishesCallerCancellationFromSessionReplacement(bool callerCancels)
    {
        await using TestFixtureDirectory fixture = new();
        using CancellationTokenSource caller = new();
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            BeforeResponse = async (_, token) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        Task<EndpointSession?> selection = runtime.SelectEndpointAsync(new("office"), caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (callerCancels)
            {
                await caller.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => selection.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreEqual("office", runtime.EndpointSessionStatus.Endpoint.Id.Value);
            }
            else
            {
                await runtime.SelectEndpointAsync(EndpointId.Local).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNull(await selection.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.AreEqual(EndpointId.Local, runtime.AppSnapshot.ActiveController.Endpoint.Id);
            }
        }
        finally { release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow("office", CatalogAction.RenameOffice)]
    [DataRow("office", CatalogAction.RenameSecond)]
    [DataRow("office", CatalogAction.RemoveOffice)]
    [DataRow("office", CatalogAction.Reload)]
    [DataRow("second", CatalogAction.RenameOffice)]
    [DataRow("second", CatalogAction.RenameSecond)]
    [DataRow("second", CatalogAction.RemoveOffice)]
    [DataRow("second", CatalogAction.Reload)]
    public async Task CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement(string initial, CatalogAction first)
    {
        await using TestFixtureDirectory fixture = new();
        foreach (CatalogAction second in Enum.GetValues<CatalogAction>())
        {
            string root = Path.Combine(fixture.Root, $"{first}-{second}");
            await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(root, new StaticConnector());
            EndpointStore disk = new(new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "service")));
            await runtime.SelectEndpointAsync(new(initial));
            EndpointId expectedActive = new(initial);
            Dictionary<EndpointId, EndpointDescriptor> expected = runtime.Endpoints.ToDictionary(item => item.Id);
            EndpointDescriptor office = expected[new("office")];
            EndpointDescriptor other = expected[new("second")];
            foreach (CatalogAction action in new[] { first, second })
            {
                EndpointDescriptor edited = action == CatalogAction.RenameSecond ? other : office;
                if (action != CatalogAction.Reload)
                {
                    if (action == CatalogAction.RemoveOffice) { expected.Remove(office.Id); }
                    else { expected[edited.Id] = edited with { DisplayName = edited.DisplayName + " updated" }; }
                    if (expectedActive == edited.Id) { expectedActive = EndpointId.Local; }
                }
                TaskCompletionSource<AppSnapshot> page = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<RuntimeSnapshot> tray = new(TaskCreationOptions.RunContinuationsAsynchronously);
                EndpointDescriptor[] expectedEntries = expected.Values.ToArray();
                EndpointDescriptor active = expected[expectedActive];
                void OnPage(object? sender, AppSnapshot snapshot)
                {
                    if (snapshot.ActiveController.Endpoint == active && snapshot.Endpoints.Count == expectedEntries.Length
                        && expectedEntries.All(snapshot.Endpoints.Contains))
                    {
                        page.TrySetResult(snapshot);
                    }
                }
                void OnTray(object? sender, RuntimeSnapshot snapshot) => tray.TrySetResult(snapshot);
                runtime.AppSnapshotChanged += OnPage;
                runtime.SnapshotChanged += OnTray;
                try
                {
                    if (action == CatalogAction.Reload) { await runtime.LoadEndpointCatalogAsync(); }
                    else if (action == CatalogAction.RemoveOffice) { await runtime.RemoveRemoteEndpointAsync(office.Id); }
                    else { await runtime.SaveRemoteEndpointAsync(new EndpointRecord(expected[edited.Id])); }
                    AppSnapshot published = await page.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    RuntimeSnapshot local = await tray.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.AreEqual(local.Core.State, published.LocalDevice.CoreState);
                    Assert.AreEqual(expected[expectedActive], published.ActiveController.Endpoint);
                    EndpointStoreLoadResult stored = await disk.LoadAsync();
                    CollectionAssert.AreEquivalent(expected.Values.Where(item => item.Kind == EndpointKind.Remote).ToArray(),
                        stored.Endpoints.Select(item => item.Descriptor).ToArray(), $"{initial}, {first}, {second}");
                }
                finally
                {
                    runtime.AppSnapshotChanged -= OnPage;
                    runtime.SnapshotChanged -= OnTray;
                }
            }
        }
    }

    [TestMethod]
    [DataRow("secret", false)]
    [DataRow("secret", true)]
    [DataRow("ca", false)]
    [DataRow("ca", true)]
    [DataRow("disable", false)]
    [DataRow("disable", true)]
    [DataRow("remove", true)]
    [DataRow("unrelated", false)]
    [DataRow("unrelated", true)]
    [DataRow("unchanged", true)]
    public async Task CatalogCommitsDuringTheFirstReadKeepOnlyTheMatchingConnection(string change, bool reloadFromDisk)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore disk = new(paths);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            BeforeResponse = async (_, token) =>
            {
                reading.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        EndpointDescriptor office = runtime.Endpoints.Single(endpoint => endpoint.Id.Value == "office")
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        EndpointRecord active = new(office, "one-secret", "one-ca");
        await runtime.SaveRemoteEndpointAsync(active);
        Task<EndpointSession?> selection = runtime.SelectEndpointAsync(office.Id);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            EndpointRecord next = change switch
            {
                "secret" => active with { SecretReference = "two-secret" },
                "ca" => active with { CertificateReference = "two-ca" },
                "disable" => active with { Descriptor = office with { IsEnabled = false } },
                "unrelated" => new(runtime.Endpoints.Single(endpoint => endpoint.Id.Value == "second") with { DisplayName = "Renamed" }),
                _ => active
            };
            if (reloadFromDisk)
            {
                if (change == "remove") { await disk.DeleteAsync(office.Id); }
                else { await disk.UpsertAsync(next); }
                await runtime.LoadEndpointCatalogAsync();
            }
            else { await runtime.SaveRemoteEndpointAsync(next); }
        }
        finally { release.TrySetResult(); }

        bool retained = change is "unrelated" or "unchanged";
        EndpointSession? selected = await selection.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(retained, selected is not null, "First read returned a transport for obsolete catalog inputs.");
        AppSnapshot page = runtime.AppSnapshot;
        Assert.AreEqual(retained ? office.Id : EndpointId.Local, page.ActiveController.Endpoint.Id);
        Assert.IsTrue(page.Endpoints.Contains(page.ActiveController.Endpoint));
        if (retained) { await runtime.SetModeAsync(ProxyMode.Direct); }
        Assert.AreEqual(retained ? 1 : 0, connector.ModePatchCount);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task InterruptedCredentialCleanupReloadsTheCommittedCatalogAndRetriesOnlyUnownedReferences(bool blockCa, bool adopted)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore disk = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        EndpointDescriptor target = EndpointUriNormalizer.CreateRemoteDescriptor(new("retiring"), "Retiring", new Uri("https://retiring.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using System.Security.Cryptography.X509Certificates.X509Certificate2 ca = TestCertificateAuthority.Create("CN=Retiring test CA");
        byte[] bytes = ca.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
        await using (ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector()))
        {
            await runtime.ProvisionRemoteEndpointAsync(target, "synthetic", bytes, null);
            await runtime.SelectEndpointAsync(target.Id);
            string lockedFile = blockCa ? paths.EndpointCertificatesFile : paths.EndpointSecretsFile;
            using FileStream locked = new(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { await runtime.RemoveRemoteEndpointAsync(target.Id); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Assert.IsFalse((await disk.LoadAsync()).Endpoints.Any(row => row.Descriptor.Id == target.Id));
            Assert.IsFalse(runtime.AppSnapshot.Endpoints.Any(endpoint => endpoint.Id == target.Id));
            Assert.AreEqual(EndpointId.Local, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        }

        if (adopted)
        {
            EndpointDescriptor successor = target with { Id = new("successor") };
            if (blockCa) { await disk.UpsertAsync(new(successor, CertificateReference: "RETIRING-CA")); }
            else { await disk.UpsertAsync(new(successor with { Security = EndpointTransportSecurity.HttpsSystemTrust }, "RETIRING-SECRET")); }
        }
        await using ClashTrayRuntime restarted = new(paths);
        await restarted.LoadEndpointCatalogAsync();
        await restarted.LoadEndpointCatalogAsync();
        Assert.AreEqual(adopted && !blockCa ? "synthetic" : null, await secrets.GetAsync("retiring-secret"));
        byte[]? remainingCa = await certificates.GetAsync("retiring-ca");
        if (adopted && blockCa) { CollectionAssert.AreEqual(bytes, remainingCa); }
        else { Assert.IsNull(remainingCa); }
    }

    [TestMethod]
    [DataRow("office", "second")]
    [DataRow("second", "office")]
    public async Task ReadersKeepAnImmutableCatalogAcrossSelectionRenameAndRemoval(string first, string second)
    {
        await using TestFixtureDirectory fixture = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector());
        await runtime.SelectEndpointAsync(new(first));
        AppSnapshot original = runtime.AppSnapshot;
        EndpointDescriptor originalActive = original.ActiveController.Endpoint;
        EndpointDescriptor[] expected = original.Endpoints.ToArray();
        using CancellationTokenSource stop = new();
        TaskCompletionSource[] ready = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        Task[] readers = ready.Select(signal => Task.Run(async () =>
        {
            do
            {
                AppSnapshot snapshot = runtime.AppSnapshot;
                Assert.AreEqual(1, snapshot.Endpoints.Count(endpoint => endpoint == snapshot.ActiveController.Endpoint && endpoint.IsEnabled));
                signal.TrySetResult();
                await Task.Delay(1);
            } while (!stop.IsCancellationRequested);
        })).ToArray();
        try
        {
            await Task.WhenAll(ready.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 4; i++)
            {
                await runtime.SelectEndpointAsync(new(second));
                await runtime.RemoveRemoteEndpointAsync(originalActive.Id);
                await runtime.SaveRemoteEndpointAsync(new(originalActive with { DisplayName = $"Renamed {i}" }));
                await runtime.SelectEndpointAsync(originalActive.Id);
                await runtime.LoadEndpointCatalogAsync();
            }
        }
        finally { await stop.CancelAsync(); await Task.WhenAll(readers); }
        CollectionAssert.AreEqual(expected, original.Endpoints.ToArray());
        Assert.AreEqual(originalActive, original.ActiveController.Endpoint);
        if (original.Endpoints is IList<EndpointDescriptor> mutable)
        {
            Assert.ThrowsExactly<NotSupportedException>(() => mutable[0] = originalActive);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReimportingTheSameCaInEitherEncodingKeepsTheConfirmedSession(bool beginWithPem)
    {
        await using TestFixtureDirectory fixture = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector());
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(new("ca-format"), "CA", new Uri("https://ca.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using X509Certificate2 ca = TestCertificateAuthority.Create("CN=Same CA");
        byte[] pem = Encoding.UTF8.GetBytes(ca.ExportCertificatePem());
        byte[] der = ca.Export(X509ContentType.Cert);
        await runtime.ProvisionRemoteEndpointAsync(remote, null, beginWithPem ? pem : der, null);
        await runtime.SelectEndpointAsync(remote.Id);
        EndpointStore disk = new(new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service")));
        async Task<string?> ReferenceAsync() => (await disk.LoadAsync()).Endpoints.Single(row => row.Descriptor.Id == remote.Id).CertificateReference;
        string? reference = await ReferenceAsync();
        long generation = runtime.AppSnapshot.ActiveController.Generation;
        foreach (byte[] encoding in new[] { der, pem, der })
        {
            await runtime.UpdateRemoteEndpointAsync(remote.Id, remote, null, encoding, null);
            Assert.AreEqual(reference, await ReferenceAsync());
            Assert.AreEqual(remote.Id, runtime.AppSnapshot.ActiveController.Endpoint.Id);
            Assert.AreEqual(generation, runtime.AppSnapshot.ActiveController.Generation);
        }
    }

    public enum CatalogAction { RenameOffice, RemoveOffice, RenameSecond, Reload }

    private static async Task<ClashTrayRuntime> CreateSelectionFixtureAsync(string root, StaticConnector connector)
    {
        ClashTrayRuntime runtime = RuntimeTestBuilder.Create(new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "service")),
            endpointSessionConnector: connector, remoteRefreshDelayAsync: (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            remoteLogStreamRunner: (_, _, _) => Task.CompletedTask);
        try
        {
            foreach (string id in new[] { "office", "second", "third" })
            {
                EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(new(id), id, new Uri($"https://{id}.example.test"));
                await runtime.SaveRemoteEndpointAsync(new EndpointRecord(descriptor));
            }
            return runtime;
        }
        catch { await runtime.DisposeAsync(); throw; }
    }

    private sealed class StaticConnector : IEndpointSessionConnector
    {
        private SnapshotHandler? _handler;
        private int _callCount;
        private int _failTraffic;

        public TaskCompletionSource<bool> ConnectEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<HttpRequestMessage, CancellationToken, Task>? BeforeResponse { get; init; }
        public Action<EndpointId>? TransportDisposing { get; init; }
        public string History { get; init; } = "[]";
        public string? ModeOverride { get; set; }
        public string? ProxyOverride { get; set; }

        public int CallCount => Volatile.Read(ref _callCount);

        public bool FailTraffic
        {
            get => Volatile.Read(ref _failTraffic) == 1;
            set
            {
                Volatile.Write(ref _failTraffic, value ? 1 : 0);
                Volatile.Read(ref _handler)?.SetFailTraffic(value);
            }
        }

        public int ModePatchCount => Volatile.Read(ref _handler)?.ModePatchCount ?? 0;

        public int ProxySelectionCount => Volatile.Read(ref _handler)?.ProxySelectionCount ?? 0;

        public int DelayRequestCount => Volatile.Read(ref _handler)?.DelayRequestCount ?? 0;

        public int SingleConnectionCloseCount =>
            Volatile.Read(ref _handler)?.SingleConnectionCloseCount ?? 0;

        public int CloseAllConnectionsCount =>
            Volatile.Read(ref _handler)?.CloseAllConnectionsCount ?? 0;

        public int ProxyProviderRefreshCount =>
            Volatile.Read(ref _handler)?.ProxyProviderRefreshCount ?? 0;

        public int RuleProviderRefreshCount =>
            Volatile.Read(ref _handler)?.RuleProviderRefreshCount ?? 0;

        public int FakeIpCacheClearCount =>
            Volatile.Read(ref _handler)?.FakeIpCacheClearCount ?? 0;

        public int DnsCacheClearCount =>
            Volatile.Read(ref _handler)?.DnsCacheClearCount ?? 0;

        public int GeoUpdateCount =>
            Volatile.Read(ref _handler)?.GeoUpdateCount ?? 0;

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "The EndpointSession takes ownership of the transport and disposes it asynchronously.")]
        public Task<EndpointSession> ConnectAsync(
            EndpointDescriptor endpoint,
            long generation,
            long selectionRevision,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _callCount);
            ConnectEntered.TrySetResult(true);
            SnapshotHandler handler = new(this, endpoint.Id);
            handler.SetFailTraffic(Volatile.Read(ref _failTraffic) == 1);
            Volatile.Write(ref _handler, handler);
            HttpClient client = new(handler, disposeHandler: true)
            {
                BaseAddress = endpoint.BaseUri
            };
            Uri webSocketUri = new UriBuilder(endpoint.BaseUri)
            {
                Scheme = endpoint.BaseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    ? "wss"
                    : "ws"
            }.Uri;
            EndpointTransport transport = new(
                endpoint,
                endpoint.BaseUri,
                webSocketUri,
                client,
                authorizationValue: null,
                customCaCertificate: null,
                bypassesSystemProxy: true);
            return Task.FromResult(new EndpointSession(
                transport,
                EndpointCapabilityDefaults.Remote,
                generation,
                selectionRevision));
        }

        public void SetTraffic(long uploadBytes, long downloadBytes)
        {
            Volatile.Read(ref _handler)?.SetTraffic(uploadBytes, downloadBytes);
        }

        private sealed class SnapshotHandler(StaticConnector connector, EndpointId endpointId) : HttpMessageHandler
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing) { connector.TransportDisposing?.Invoke(endpointId); }
                base.Dispose(disposing);
            }

            private long _uploadBytes = 11;
            private long _downloadBytes = 12;
            private string _mode = "global";
            private int _modePatchCount;
            private string _proxy = "node";
            private int _proxySelectionCount;
            private int _delayRequestCount;
            private int _remainingConnections = 2;
            private int _singleConnectionCloseCount;
            private int _closeAllConnectionsCount;
            private int _proxyProviderRefreshCount;
            private int _ruleProviderRefreshCount;
            private int _fakeIpCacheClearCount;
            private int _dnsCacheClearCount;
            private int _geoUpdateCount;
            private int _failTraffic;

            public bool FailTraffic => Volatile.Read(ref _failTraffic) == 1;

            public int ModePatchCount => Volatile.Read(ref _modePatchCount);

            public int ProxySelectionCount => Volatile.Read(ref _proxySelectionCount);

            public int DelayRequestCount => Volatile.Read(ref _delayRequestCount);

            public int SingleConnectionCloseCount =>
                Volatile.Read(ref _singleConnectionCloseCount);

            public int CloseAllConnectionsCount =>
                Volatile.Read(ref _closeAllConnectionsCount);

            public int ProxyProviderRefreshCount =>
                Volatile.Read(ref _proxyProviderRefreshCount);

            public int RuleProviderRefreshCount =>
                Volatile.Read(ref _ruleProviderRefreshCount);

            public int FakeIpCacheClearCount =>
                Volatile.Read(ref _fakeIpCacheClearCount);

            public int DnsCacheClearCount =>
                Volatile.Read(ref _dnsCacheClearCount);

            public int GeoUpdateCount =>
                Volatile.Read(ref _geoUpdateCount);

            public void SetTraffic(long uploadBytes, long downloadBytes)
            {
                Interlocked.Exchange(ref _uploadBytes, uploadBytes);
                Interlocked.Exchange(ref _downloadBytes, downloadBytes);
            }

            public void SetFailTraffic(bool fail) => Volatile.Write(ref _failTraffic, fail ? 1 : 0);

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (connector.BeforeResponse is { } before) { await before(request, cancellationToken); }
                long uploadBytes = Interlocked.Read(ref _uploadBytes);
                long downloadBytes = Interlocked.Read(ref _downloadBytes);
                if (request.RequestUri?.AbsolutePath == "/traffic" && FailTraffic)
                {
                    throw new HttpRequestException("simulated traffic refresh failure");
                }
                if (request.Method == HttpMethod.Patch
                    && request.RequestUri?.AbsolutePath == "/configs")
                {
                    using JsonDocument payload = JsonDocument.Parse(
                        await request.Content!.ReadAsStringAsync(cancellationToken));
                    string? requestedMode = payload.RootElement
                        .GetProperty("mode")
                        .GetString();
                    if (!string.IsNullOrWhiteSpace(requestedMode))
                    {
                        Volatile.Write(ref _mode, requestedMode);
                    }

                    Interlocked.Increment(ref _modePatchCount);
                }

                if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/proxies/Auto")
                {
                    using JsonDocument payload = JsonDocument.Parse(
                        await request.Content!.ReadAsStringAsync(cancellationToken));
                    string? requestedProxy = payload.RootElement
                        .GetProperty("name")
                        .GetString();
                    if (!string.IsNullOrWhiteSpace(requestedProxy))
                    {
                        Volatile.Write(ref _proxy, requestedProxy);
                    }

                    Interlocked.Increment(ref _proxySelectionCount);
                }

                if (request.RequestUri?.AbsolutePath is "/group/Auto/delay"
                    or "/proxies/backup/delay")
                {
                    Interlocked.Increment(ref _delayRequestCount);
                }

                if (request.Method == HttpMethod.Delete
                    && request.RequestUri?.AbsolutePath == "/connections/c1")
                {
                    Volatile.Write(ref _remainingConnections, 1);
                    Interlocked.Increment(ref _singleConnectionCloseCount);
                }
                else if (request.Method == HttpMethod.Delete
                    && request.RequestUri?.AbsolutePath == "/connections")
                {
                    Volatile.Write(ref _remainingConnections, 0);
                    Interlocked.Increment(ref _closeAllConnectionsCount);
                }

                if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/providers/proxies/RemoteProxy")
                {
                    Interlocked.Increment(ref _proxyProviderRefreshCount);
                }
                else if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/providers/rules/RemoteRules")
                {
                    Interlocked.Increment(ref _ruleProviderRefreshCount);
                }

                if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/cache/fakeip/flush")
                {
                    Interlocked.Increment(ref _fakeIpCacheClearCount);
                }
                else if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/cache/dns/flush")
                {
                    Interlocked.Increment(ref _dnsCacheClearCount);
                }
                else if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/configs/geo")
                {
                    Interlocked.Increment(ref _geoUpdateCount);
                }

                int remainingConnections = Volatile.Read(ref _remainingConnections);
                string body = request.RequestUri?.AbsolutePath switch
                {
                    "/configs" => "{\"mode\":\""
                        + (connector.ModeOverride ?? Volatile.Read(ref _mode))
                        + "\",\"tun\":{\"enable\":false}}",
                    "/proxies" => "{\"proxies\":{\"Auto\":{\"type\":\"Selector\",\"now\":\""
                        + (connector.ProxyOverride ?? Volatile.Read(ref _proxy))
                        + "\",\"all\":[\"node\",\"backup\"]},\"node\":{\"type\":\"Direct\"},\"backup\":{\"type\":\"Direct\"}}}",
                    "/proxies/backup/delay" => """{"delay":123}""",
                    "/group/Auto/delay" => """{"node":123,"backup":456}""",
                    "/traffic" => $$"""{"upTotal":{{uploadBytes}},"downTotal":{{downloadBytes}},"up":1,"down":2}"""
                        + "\n",
                    "/memory" => """{"inuse":22}"""
                        + "\n",
                    "/connections" when remainingConnections == 2 => """{"connections":[{"id":"c1","metadata":{"network":"tcp","sourceIP":"10.0.0.2","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":1,"download":2,"start":"2026-09-15T00:00:00Z"},{"id":"c2","metadata":{"network":"tcp","sourceIP":"10.0.0.3","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":3,"download":4,"start":"2026-09-15T00:00:01Z"}]}""",
                    "/connections" when remainingConnections == 1 => """{"connections":[{"id":"c2","metadata":{"network":"tcp","sourceIP":"10.0.0.3","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":3,"download":4,"start":"2026-09-15T00:00:01Z"}]}""",
                    "/connections" => """{"connections":[]}""",
                    "/rules" => """{"rules":[]}""",
                    "/providers/proxies" => """{"providers":{}}""",
                    "/providers/rules" => """{"providers":{}}""",
                    "/logs" => connector.History,
                    _ => "{}"
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        }
    }

    private sealed class BlockingConnector : IEndpointSessionConnector
    {
        public TaskCompletionSource<bool> ConnectEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<EndpointSession> ConnectAsync(
            EndpointDescriptor endpoint,
            long generation,
            long selectionRevision,
            CancellationToken cancellationToken)
        {
            ConnectEntered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocking connector unexpectedly completed.");
        }
    }

    private sealed class BlockingMutationHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _releaseMutation = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> MutationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseMutation() => _releaseMutation.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? path = request.RequestUri?.AbsolutePath;
            if (request.Method == HttpMethod.Patch
                && path == "/configs"
                && !MutationEntered.Task.IsCompleted)
            {
                MutationEntered.TrySetResult(true);
                await _releaseMutation.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NoContent)
                {
                    Content = new StringContent(string.Empty)
                };
            }

            string body = path switch
            {
                "/version" => """{"version":"v1.19.30"}""",
                "/configs" => """{"mode":"direct","tun":{"enable":false}}""",
                "/traffic" => """{"upTotal":0,"downTotal":0,"up":0,"down":0}""",
                "/memory" => """{"inuse":0}""",
                "/connections" => """{"connections":[]}""",
                "/rules" => """{"rules":[]}""",
                "/providers/proxies" => """{"providers":{}}""",
                "/providers/rules" => """{"providers":{}}""",
                _ => "{}"
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
        }
    }
}
