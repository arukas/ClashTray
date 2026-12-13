using System.Net;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeDataRefreshCoordinatorTests
{
    private readonly List<IDisposable> _disposables = [];

    [TestCleanup]
    public void Cleanup()
    {
        foreach (IDisposable disposable in _disposables)
        {
            disposable.Dispose();
        }
    }

    [TestMethod]
    public async Task EveryDemandCombinationReadsExactlyTheRequestedResourcesInBothPipelines()
    {
        List<string> paths = [];
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return OptionalResponse(path);
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(new(CreateSnapshot(CoreState.Running)),
            static (_, _, _, _) => true, static (_, _, _, _, _) => { }, static () => { }, static () => { });
        for (ControllerDataDemand demand = 0; demand <= ControllerDataDemand.All; demand++)
        {
            List<string> expected = [];
            if (demand.HasFlag(ControllerDataDemand.Metrics)) { expected.AddRange(["/traffic", "/memory"]); }
            if (demand.HasFlag(ControllerDataDemand.Proxies)) { expected.Add("/proxies"); }
            if (demand.HasFlag(ControllerDataDemand.Connections)) { expected.Add("/connections"); }
            if (demand.HasFlag(ControllerDataDemand.Rules)) { expected.Add("/rules"); }
            if (demand.HasFlag(ControllerDataDemand.Providers)) { expected.AddRange(["/providers/proxies", "/providers/rules"]); }

            paths.Clear();
            await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand);
            CollectionAssert.AreEquivalent(expected, paths, $"Local {demand}");
            paths.Clear();
            await MihomoControllerSnapshotReader.ReadWithDemandAsync(api, "test", "test", null, false, demand);
            expected.Add("/configs");
            CollectionAssert.AreEquivalent(expected, paths, $"Remote {demand}");
        }
    }

    [TestMethod]
    public async Task SkippingOptionalDataPreservesConfirmedValuesAndAvailability()
    {
        List<string> paths = [];
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return OptionalResponse(path);
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, static (_, _, _, _) => true,
            static (_, _, _, _, _) => { }, static () => { }, static () => { });
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);
        RuntimeSnapshot confirmed = store.Snapshot;
        paths.Clear();

        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand: ControllerDataDemand.None);
        Assert.AreEqual(0, paths.Count);
        Assert.AreSame(confirmed, store.Snapshot);
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand: ControllerDataDemand.Proxies);
        Assert.AreEqual(1, paths.Count);
        Assert.AreEqual("/proxies", paths[0]);
        Assert.IsTrue(store.Snapshot.Core.TrafficAvailable);
        Assert.IsTrue(store.Snapshot.Core.MemoryAvailable);
        Assert.AreEqual(confirmed.Core.MemoryBytes, store.Snapshot.Core.MemoryBytes);
        Assert.AreSame(confirmed.Connections, store.Snapshot.Connections);
        Assert.AreSame(confirmed.Rules, store.Snapshot.Rules);
        Assert.AreEqual(confirmed.ConnectionsSummary, store.Snapshot.ConnectionsSummary);
        Assert.AreEqual(confirmed.RulesSummary, store.Snapshot.RulesSummary);
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            coordinator.RefreshOptionalDataAsync(api, cancellation.Token, demand: ControllerDataDemand.None));
    }

    [TestMethod]
    public async Task RemoteListsReuseOnlyEqualRowsAndReportTruncationIndependently()
    {
        string[] rules = Enumerable.Range(0, 5_000).Select(i => $"[\"DOMAIN\",\"{i}.test\",\"DIRECT\"]").ToArray();
        string[] connections = Enumerable.Range(0, 2_000).Select(i =>
            $"{{\"id\":\"{i}\",\"start\":\"2026-01-01T00:00:00Z\",\"metadata\":{{}}}}").ToArray();
        bool truncated = false;
        MihomoApiClient api = CreateApiClient(request => request.RequestUri!.AbsolutePath switch
        {
            "/rules" => Json(ListJson("rules", rules)),
            "/connections" => Json(ListJson("connections", connections)),
            "/proxies" => Json("""{"proxies":{"g":{"type":"Selector","now":"a","all":["a"]},"a":{"type":"Direct"}}}"""),
            "/providers/proxies" or "/providers/rules" => Json("""{"providers":{"p":{"type":"HTTP"}}}"""),
            _ => OptionalResponse(request.RequestUri.AbsolutePath)
        });
        MihomoControllerSnapshotData first = await Read(null);
        Assert.IsNull(first.ErrorMessage);
        Assert.AreEqual(5_000, first.Rules.Count);
        Assert.AreEqual(2_000, first.Connections.Count);
        Assert.AreEqual(1, first.Providers.Count);
        Assert.AreEqual(1, first.RuleProviders.Count);
        MihomoControllerSnapshotData same = await Read(first);
        Assert.IsNull(same.ErrorMessage);
        Assert.AreSame(first.Rules, same.Rules);
        Assert.AreSame(first.Connections, same.Connections);
        Assert.AreSame(first.ProxyGroups, same.ProxyGroups);
        Assert.AreSame(first.ProxyNodes, same.ProxyNodes);
        Assert.AreSame(first.Providers, same.Providers);
        Assert.AreSame(first.RuleProviders, same.RuleProviders);

        truncated = true;
        MihomoControllerSnapshotData longer = await Read(same);
        Assert.AreSame(first.Rules, longer.Rules);
        Assert.AreSame(first.Connections, longer.Connections);
        Assert.AreEqual(new ControllerListSummary(5_001, true), longer.RulesSummary);
        Assert.AreEqual(new ControllerListSummary(2_001, true), longer.ConnectionsSummary);
        Assert.AreEqual(2_001, longer.Status.ConnectionCount);

        rules[^1] = """["DOMAIN","last.test","REJECT"]""";
        (connections[0], connections[1]) = (connections[1], connections[0]);
        MihomoControllerSnapshotData changed = await Read(longer);
        Assert.AreEqual("last.test", changed.Rules[^1].Payload);
        Assert.AreEqual("1", changed.Connections[0].Id);
        MihomoControllerSnapshotData fresh = await Read(null);
        Assert.AreNotSame(changed.Rules, fresh.Rules);
        Assert.AreNotSame(changed.Connections, fresh.Connections);

        Task<MihomoControllerSnapshotData> Read(MihomoControllerSnapshotData? previous) =>
            MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", previous, includeLogs: false);
        string ListJson(string key, string[] items) => $"{{\"{key}\":[{string.Join(',', items)}{(truncated ? ",{}" : "")}]}}";
        static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    [TestMethod]
    public async Task ProviderDemandDoesNotReadOrReplaceRulesInEitherControllerPipeline()
    {
        List<string> paths = [];
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return OptionalResponse(path);
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, static (_, _, _, _) => true,
            static (_, _, _, _, _) => { }, static () => { }, static () => { });
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);
        RuntimeSnapshot previous = store.Snapshot;
        paths.Clear();
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand: ControllerDataDemand.Providers);
        Assert.AreEqual(2, paths.Count);
        Assert.IsTrue(paths.Contains("/providers/proxies", StringComparer.Ordinal));
        Assert.IsTrue(paths.Contains("/providers/rules", StringComparer.Ordinal));
        Assert.AreSame(previous.Rules, store.Snapshot.Rules);
        Assert.AreEqual(previous.RulesSummary, store.Snapshot.RulesSummary);
        MihomoControllerSnapshotData controllerData = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", includeLogs: false);
        paths.Clear();
        MihomoControllerSnapshotData current = await MihomoControllerSnapshotReader.ReadWithDemandAsync(
            api, "test", "test", controllerData, includeLogs: false, ControllerDataDemand.Providers);
        Assert.AreEqual(3, paths.Count);
        Assert.IsFalse(paths.Contains("/rules", StringComparer.Ordinal));
        Assert.AreSame(controllerData.Rules, current.Rules);
        Assert.AreEqual(controllerData.RulesSummary, current.RulesSummary);
    }

    [TestMethod]
    public async Task FiveMinutesOfHiddenPollingRequestsThirtyOptionalResourcesInsteadOfSixHundred()
    {
        List<string> paths = [];
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return OptionalResponse(path);
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, static (_, _, _, _) => true,
            static (_, _, _, _, _) => { }, static () => { }, static () => { });
        PanelRefreshPolicyTests.PollingClock clock = new();
        PanelRefreshPolicy policy = new(clock);
        policy.Set(false, ControllerPanelPage.Proxy);
        for (int poll = 0; poll < 150; poll++)
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None,
                demand: policy.GetPollingDemand(EndpointKind.Local, true));
        }

        Assert.AreEqual(30, paths.Count);
        Assert.AreEqual(10, paths.Count(path => path == "/traffic"));
        Assert.AreEqual(10, paths.Count(path => path == "/memory"));
        Assert.AreEqual(10, paths.Count(path => path == "/connections"));
        Assert.IsFalse(paths.Any(path => path is "/proxies" or "/rules" or "/providers/proxies" or "/providers/rules"));
        Assert.AreEqual(100, store.Snapshot.Core.UploadBytes);
    }

    [TestMethod]
    public async Task DemandRefreshDiscardsResponseAfterBindingChangesDuringRequest()
    {
        for (ControllerDataDemand demand = (ControllerDataDemand)1; demand <= ControllerDataDemand.All; demand++)
        {
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool current = true;
            using AsyncDelegateHandler handler = new(async (request, cancellation) =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(cancellation);
                return OptionalResponse(request.RequestUri!.AbsolutePath);
            });
            using HttpClient client = new(handler);
            MihomoApiClient api = new(client, new Uri("http://127.0.0.1:9090/"), string.Empty);
            RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
            RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, (_, _, _, _) => current,
                static (_, _, _, _, _) => { }, static () => { }, static () => { });
            RuntimeSnapshot before = store.Snapshot;
            Task refresh = coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand: demand);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                current = false;
                release.TrySetResult();
                await refresh.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreSame(before, store.Snapshot);
            }
            finally
            {
                release.TrySetResult();
            }
        }
    }

    [TestMethod]
    public async Task ControllerReaderWithoutOptionalDemandStillConfirmsConfigurationAndPreservesCachedLists()
    {
        List<string> paths = [];
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            return path == "/configs"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"mode\":\"global\"}") }
                : OptionalResponse(path);
        });
        MihomoControllerSnapshotData previous = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", includeLogs: false);
        paths.Clear();
        MihomoControllerSnapshotData current = await MihomoControllerSnapshotReader.ReadWithDemandAsync(
            api, "test", "test", previous, includeLogs: false, ControllerDataDemand.None);
        Assert.AreEqual(1, paths.Count);
        Assert.AreEqual("/configs", paths[0]);
        Assert.AreEqual(ProxyMode.Global, current.Status.Mode);
        Assert.AreEqual(previous.Status.ConnectionCount, current.Status.ConnectionCount);
        Assert.IsTrue(current.Status.TrafficAvailable);
        Assert.IsTrue(current.Status.MemoryAvailable);
        Assert.AreSame(previous.Connections, current.Connections);
        Assert.AreSame(previous.Rules, current.Rules);
        Assert.AreEqual(previous.ConnectionsSummary, current.ConnectionsSummary);
        Assert.AreEqual(previous.RulesSummary, current.RulesSummary);
        Assert.IsNotNull(current.LastConfirmedAt);
        Assert.IsNull(current.ErrorMessage);
        paths.Clear();
        await MihomoControllerSnapshotReader.ReadWithDemandAsync(
            api, "test", "test", current, includeLogs: false, ControllerDataDemand.Metrics);
        Assert.AreEqual(3, paths.Count);
        Assert.IsTrue(paths.Contains("/configs", StringComparer.Ordinal));
        Assert.IsTrue(paths.Contains("/traffic", StringComparer.Ordinal));
        Assert.IsTrue(paths.Contains("/memory", StringComparer.Ordinal));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProviderEndpointsUpdateIndependentlyInEveryFailureCombination(bool local)
    {
        int failing = 0;
        int revision = 0;
        HashSet<string> attempted = new(StringComparer.Ordinal);
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path is not ("/providers/proxies" or "/providers/rules")) { return OptionalResponse(path); }
            attempted.Add(path);
            int bit = path == "/providers/proxies" ? 1 : 2;
            if ((failing & bit) != 0) { return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"providers\":{{\"item-{revision}\":{{}}}}}}")
            };
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, static (_, _, _, _) => true,
            static (_, _, _, _, _) => { }, static () => { }, static () => { });
        MihomoControllerSnapshotData? remote = null;
        string expectedProxy = string.Empty, expectedRule = string.Empty;
        foreach (int mask in new[] { 0, 1, 2, 3, 2, 1, 0 })
        {
            revision++;
            failing = mask;
            attempted.Clear();
            if (local) { await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None, demand: ControllerDataDemand.Providers); }
            else
            {
                remote = await MihomoControllerSnapshotReader.ReadWithDemandAsync(api, "test", "test", remote, false, ControllerDataDemand.Providers);
                Assert.AreEqual(mask != 0, remote.ErrorMessage is not null);
            }
            if ((mask & 1) == 0) { expectedProxy = $"item-{revision}"; }
            if ((mask & 2) == 0) { expectedRule = $"item-{revision}"; }
            Assert.AreEqual(2, attempted.Count, $"provider requests, mask={mask}");
            Assert.AreEqual(expectedProxy, (local ? store.Snapshot.Providers : remote!.Providers).Single().Name);
            Assert.AreEqual(expectedRule, (local ? store.Snapshot.RuleProviders : remote!.RuleProviders).Single().Name);
        }
    }

    [TestMethod]
    public async Task SkippingAnUnavailablePageCannotConfirmItsRecovery()
    {
        HashSet<string> failures = new(StringComparer.Ordinal);
        List<string> reads = [];
        MihomoApiClient api = CreateApiClient(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            reads.Add(path);
            return failures.Contains(path) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : OptionalResponse(path);
        });
        (ControllerDataDemand Demand, string Path)[] resources = [(ControllerDataDemand.Rules, "/rules"),
            (ControllerDataDemand.Providers, "/providers/rules"), (ControllerDataDemand.Proxies, "/proxies"),
            (ControllerDataDemand.Connections, "/connections"), (ControllerDataDemand.Metrics, "/traffic")];
        for (int mask = 1; mask < (1 << resources.Length); mask++)
        {
            failures.Clear();
            MihomoControllerSnapshotData confirmed = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", includeLogs: false);
            for (int i = 0; i < resources.Length; i++)
            {
                if ((mask & (1 << i)) != 0) { failures.Add(resources[i].Path); }
            }
            MihomoControllerSnapshotData snapshot = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", confirmed, false);
            Assert.IsNotNull(snapshot.ErrorMessage);
            reads.Clear();
            snapshot = await MihomoControllerSnapshotReader.ReadWithDemandAsync(api, "test", "test", snapshot, false, ControllerDataDemand.None);
            Assert.IsNotNull(snapshot.ErrorMessage, $"mask={mask}");
            Assert.AreEqual(confirmed.LastConfirmedAt, snapshot.LastConfirmedAt);
            Assert.AreEqual("/configs", reads.Single());
            foreach ((ControllerDataDemand demand, string path) in resources)
            {
                failures.Remove(path);
                snapshot = await MihomoControllerSnapshotReader.ReadWithDemandAsync(api, "test", "test", snapshot, false, demand);
                Assert.AreEqual(failures.Count != 0, snapshot.ErrorMessage is not null, $"mask={mask}, recovering {path}");
                if (failures.Count != 0) { Assert.AreEqual(confirmed.LastConfirmedAt, snapshot.LastConfirmedAt); }
            }
        }
    }

    private static HttpResponseMessage OptionalResponse(string path) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(path switch
        {
            "/configs" => """{"mode":"rule"}""",
            "/traffic" => "{\"upTotal\":100,\"downTotal\":200,\"up\":3,\"down\":4}\n",
            "/memory" => "{\"inuse\":42}\n",
            "/connections" => "{\"connections\":[{\"id\":\"kept\"}]}",
            "/rules" => "{\"rules\":[[\"DOMAIN\",\"example.invalid\",\"DIRECT\"]]}",
            _ => "{}"
        })
    };

    private sealed class AsyncDelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    [TestMethod]
    public async Task TruncatedListsKeepReportedCountsAndSummariesThroughFailuresAndAppProjection()
    {
        string connections = "{\"connections\":[" + string.Join(',', Enumerable.Range(0, 2001).Select(i => $"{{\"id\":\"{i}\"}}")) + "]}";
        string rules = "{\"rules\":[" + string.Join(',', Enumerable.Repeat("[\"DOMAIN\",\"example.invalid\",\"DIRECT\"]", 5001)) + "]}";
        bool fail = false;
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(request => new HttpResponseMessage(fail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri?.AbsolutePath switch { "/connections" => connections, "/rules" => rules, _ => "{}" })
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(store, static (_, _, _, _) => true, static (_, _, _, _, _) => { }, static () => { }, static () => { });
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);
        RuntimeSnapshot accepted = store.Snapshot;
        Assert.AreEqual(2001, accepted.Core.ConnectionCount);
        Assert.AreEqual(2000, accepted.Connections.Count);
        Assert.AreEqual(new ControllerListSummary(2001, true), accepted.ConnectionsSummary);
        Assert.AreEqual(5000, accepted.Rules.Count);
        Assert.AreEqual(new ControllerListSummary(5001, true), accepted.RulesSummary);
        RuntimeSnapshot projected = RuntimeSnapshotAdapter.ToRuntimeSnapshot(RuntimeSnapshotAdapter.ToAppSnapshot(accepted, new AppSettings()));
        Assert.AreEqual(accepted.ConnectionsSummary, projected.ConnectionsSummary);
        Assert.AreEqual(accepted.RulesSummary, projected.RulesSummary);
        MihomoControllerSnapshotData controllerData = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", includeLogs: false);
        Assert.AreEqual(2001, controllerData.Status.ConnectionCount);
        Assert.AreEqual(accepted.ConnectionsSummary, controllerData.ConnectionsSummary);
        Assert.AreEqual(accepted.RulesSummary, controllerData.RulesSummary);
        fail = true;
        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);
        Assert.AreSame(accepted.Connections, store.Snapshot.Connections);
        Assert.AreSame(accepted.Rules, store.Snapshot.Rules);
        Assert.AreEqual(accepted.ConnectionsSummary, store.Snapshot.ConnectionsSummary);
        Assert.AreEqual(accepted.RulesSummary, store.Snapshot.RulesSummary);
        Assert.AreEqual(2001, store.Snapshot.Core.ConnectionCount);
        MihomoControllerSnapshotData retained = await MihomoControllerSnapshotReader.ReadAsync(api, "test", "test", controllerData, includeLogs: false);
        Assert.AreSame(controllerData.Connections, retained.Connections);
        Assert.AreEqual(controllerData.ConnectionsSummary, retained.ConnectionsSummary);
        Assert.AreEqual(controllerData.RulesSummary, retained.RulesSummary);
    }

    [TestMethod]
    public async Task OptionalDataRefreshSkipsCommitWhenBindingIsStale()
    {
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        int handlerCalls = 0;
        int throttled = 0;
        int published = 0;
        MihomoApiClient api = CreateApiClient(_ =>
        {
            handlerCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(
            store,
            static (_, _, _, _) => false,
            static (_, _, _, _, _) => { },
            () => throttled++,
            () => published++);
        RuntimeSnapshot before = store.Snapshot;

        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);

        Assert.AreEqual(0, handlerCalls);
        Assert.AreSame(before, store.Snapshot);
        Assert.AreEqual(0, throttled);
        Assert.AreEqual(0, published);
    }

    [TestMethod]
    public async Task OptionalDataRefreshCommitsAllFactsWhenBindingIsCurrent()
    {
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        int throttled = 0;
        MihomoApiClient api = CreateApiClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(_.RequestUri?.AbsolutePath switch
            {
                "/proxies" => "{\"proxies\":{}}",
                "/traffic" => "{\"upTotal\":100,\"downTotal\":200,\"up\":3,\"down\":4}\n",
                "/memory" => "{\"inuse\":42}\n",
                "/connections" => "{\"connections\":[]}",
                "/rules" => "{\"rules\":[]}",
                "/providers/proxies" => "{\"providers\":{}}",
                "/providers/rules" => "{\"providers\":{}}",
                _ => "{}"
            })
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(
            store,
            static (_, _, _, _) => true,
            static (_, _, _, _, _) => { },
            () => throttled++,
            static () => { });

        await coordinator.RefreshOptionalDataAsync(api, CancellationToken.None);

        RuntimeSnapshot snapshot = store.Snapshot;
        Assert.AreEqual(100, snapshot.Core.UploadBytes);
        Assert.AreEqual(200, snapshot.Core.DownloadBytes);
        Assert.AreEqual(3, snapshot.Core.UploadBytesPerSecond);
        Assert.AreEqual(4, snapshot.Core.DownloadBytesPerSecond);
        Assert.IsTrue(snapshot.Core.TrafficAvailable);
        Assert.AreEqual(42, snapshot.Core.MemoryBytes);
        Assert.IsTrue(snapshot.Core.MemoryAvailable);
        Assert.AreEqual(0, snapshot.Core.ConnectionCount);
        Assert.AreEqual(1, throttled);
    }

    [TestMethod]
    public async Task ProxyDataFallsBackToLastSnapshotOnControllerFailure()
    {
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        List<string> failures = [];
        MihomoApiClient api = CreateApiClient(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom")
        });
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(
            store,
            static (_, _, _, _) => true,
            (phase, _, _, _, _) => failures.Add(phase),
            static () => { },
            static () => { });

        ProxyDataResult result = await coordinator.TryGetProxyDataAsync(api, CancellationToken.None);

        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(0, result.Groups.Count);
        Assert.AreEqual(0, result.Nodes.Count);
        CollectionAssert.Contains(failures, "代理数据刷新");
    }

    [TestMethod]
    public async Task ModeSnapshotRefreshCommitsParsedMode()
    {
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        int published = 0;
        MihomoApiClient api = CreateApiClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"mode\":\"global\"}")
        });
        MihomoControllerSessionRegistry registry = new();
        MihomoControllerSession session = registry.Attach(
            api,
            ControllerEndpointFactory.CreateLocal(9090),
            EndpointCapabilityDefaults.Local);
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(
            store,
            static (_, _, _, _) => true,
            static (_, _, _, _, _) => { },
            static () => { },
            () => published++,
            new ControllerSessionGuard(registry));

        await coordinator.RefreshModeSnapshotAsync(api, session.Generation, CancellationToken.None);

        Assert.AreEqual(ProxyMode.Global, store.Snapshot.Core.Mode);
        Assert.AreEqual(1, published);
    }

    [TestMethod]
    public async Task ModeSnapshotRefreshRejectsReplacedSession()
    {
        RuntimeStateStore store = new(CreateSnapshot(CoreState.Running));
        MihomoApiClient api = CreateApiClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"mode\":\"global\"}")
        });
        MihomoControllerSessionRegistry registry = new();
        MihomoControllerSession session = registry.Attach(
            api,
            ControllerEndpointFactory.CreateLocal(9090),
            EndpointCapabilityDefaults.Local);
        registry.Detach();
        RuntimeDataRefreshCoordinator coordinator = CreateCoordinator(
            store,
            static (_, _, _, _) => true,
            static (_, _, _, _, _) => { },
            static () => { },
            static () => { },
            new ControllerSessionGuard(registry));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => coordinator.RefreshModeSnapshotAsync(api, session.Generation, CancellationToken.None));
        Assert.AreEqual(ProxyMode.Rule, store.Snapshot.Core.Mode);
    }

    private MihomoApiClient CreateApiClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        DelegateHandler handler = new(responder);
        _disposables.Add(handler);
        HttpClient client = new(handler, disposeHandler: false);
        _disposables.Add(client);
        return new MihomoApiClient(client, new Uri("http://127.0.0.1:9090/"), string.Empty);
    }

    private RuntimeDataRefreshCoordinator CreateCoordinator(
        RuntimeStateStore store,
        Func<MihomoApiClient, long, long, long, bool> isCurrentCoreBinding,
        ControllerFailureLogger failureLogger,
        Action requestThrottledPublish,
        Action publish,
        ControllerSessionGuard? controllerGuard = null)
    {
        SemaphoreSlim dataRefreshLock = new(1, 1);
        _disposables.Add(dataRefreshLock);
        return new RuntimeDataRefreshCoordinator(
            store,
            controllerGuard ?? new ControllerSessionGuard(new MihomoControllerSessionRegistry()),
            dataRefreshLock,
            static () => new CoreBindingEpochs(1, 1, 1),
            isCurrentCoreBinding,
            failureLogger,
            _ =>
            {
                requestThrottledPublish();
                return Task.CompletedTask;
            },
            publish);
    }

    private static RuntimeSnapshot CreateSnapshot(CoreState coreState) =>
        new(
            new CoreStatus(
                coreState,
                null,
                null,
                ProxyMode.Rule,
                0,
                0,
                0,
                0,
                0,
                0,
                null),
            SystemProxyState.Off,
            TunState.Unavailable,
            SubscriptionState.Idle,
            [],
            [],
            [],
            [],
            [],
            [],
            [],
            [],
            null);

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
