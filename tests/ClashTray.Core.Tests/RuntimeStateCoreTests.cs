using ClashTray.Testing;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeStateCoreTests
{
    [TestMethod]
    public async Task HiddenPanelRefreshStillConfirmsCoreHealthAndReopeningFetchesSelectedPage()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using RuntimeControllerHandler handler = new();
        using HttpClient client = new(handler);
        MihomoApiClient api = new(client, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program")));
        try
        {
            runtime.AttachControllerForTesting(api, usingServiceCore: false);
            await runtime.RefreshControllerDataForTestingAsync();
            while (handler.RequestedPaths.TryDequeue(out _)) { }
            runtime.SetPanelRefreshContext(false, ControllerPanelPage.Proxy);
            for (int poll = 0; poll < 3; poll++)
            {
                await runtime.RefreshPollingDataForTestingAsync();
            }
            Assert.AreEqual(3, handler.RequestedPaths.Count(path => path == "/version"));
            Assert.AreEqual(3, handler.RequestedPaths.Count(path => path == "/configs"));
            Assert.IsFalse(handler.RequestedPaths.Any(path => path is "/connections" or "/proxies" or "/traffic" or "/memory" or "/rules"));
            Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
            Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
            Assert.IsTrue(runtime.Snapshot.Core.TrafficAvailable);
            Assert.IsTrue(runtime.Snapshot.Core.MemoryAvailable);
            while (handler.RequestedPaths.TryDequeue(out _)) { }
            runtime.SetPanelRefreshContext(true, ControllerPanelPage.Rules);
            await runtime.RefreshPanelDataAsync();
            Assert.IsTrue(handler.RequestedPaths.Contains("/rules", StringComparer.Ordinal));
            Assert.IsTrue(handler.RequestedPaths.Contains("/providers/rules", StringComparer.Ordinal));
            Assert.IsFalse(handler.RequestedPaths.Contains("/proxies", StringComparer.Ordinal));
        }
        finally
        {
            await runtime.DisposeAsync();
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }

    [TestMethod]
    public async Task MetricFailureKeepsLastValuesAndDoesNotStopConfirmedCore()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), "test-secret");
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        await runtime.RefreshControllerDataForTestingAsync();

        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsTrue(runtime.Snapshot.Core.TrafficAvailable);
        Assert.IsTrue(runtime.Snapshot.Core.MemoryAvailable);
        Assert.AreEqual(11, runtime.Snapshot.Core.UploadBytes);
        Assert.AreEqual(22, runtime.Snapshot.Core.MemoryBytes);

        handler.FailMetrics = true;
        await runtime.RefreshControllerDataForTestingAsync();

        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        Assert.IsFalse(runtime.Snapshot.Core.TrafficAvailable);
        Assert.IsFalse(runtime.Snapshot.Core.MemoryAvailable);
        Assert.AreEqual(11, runtime.Snapshot.Core.UploadBytes);
        Assert.AreEqual(22, runtime.Snapshot.Core.MemoryBytes);
        Assert.IsTrue(runtime.Snapshot.Logs.Any(log => log.Message.Contains("/traffic", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void InitialHistoryPreservesLiveIdentityAcrossEveryBoundedOverlap()
    {
        IEnumerable<(int, int, int)> cases = from size in Enumerable.Range(1, 5)
                    from liveRows in Enumerable.Range(0, size + 3)
                    from historyRows in Enumerable.Range(0, size + 3)
                    select (size, liveRows, historyRows);
        foreach ((int capacity, int liveCount, int historyCount) in cases)
        {
            BoundedLogBuffer buffer = BoundedLogBuffer.WithInitialHistory(capacity);
            LogEntry[] live = Rows("live", liveCount);
            LogEntry[] history = Rows("history", historyCount);
            foreach (LogEntry entry in live) { buffer.Add(entry); }
            LogEntry[] visible = buffer.Snapshot().ToArray();
            buffer.PrependInitialHistory(history);
            IReadOnlyList<LogEntry> result = buffer.Snapshot();
            CollectionAssert.AreEqual(history.Concat(live).TakeLast(capacity).Select(row => row.Message).ToArray(),
                result.Select(row => row.Message).ToArray());
            CollectionAssert.AreEqual(visible, result.TakeLast(visible.Length).ToArray());
            Assert.IsTrue(result.Zip(result.Skip(1)).All(pair => pair.First.Sequence < pair.Second.Sequence));
            buffer.PrependInitialHistory(Rows("duplicate", 1));
            Assert.AreSame(result, buffer.Snapshot());
            buffer.Clear();
            buffer.PrependInitialHistory(history);
            Assert.AreEqual(0, buffer.Snapshot().Count);
        }
        static LogEntry[] Rows(string prefix, int count) => Enumerable.Range(0, count)
            .Select(index => new LogEntry(DateTimeOffset.UnixEpoch, "source", "info", $"{prefix}-{index}")).ToArray();
    }

    [TestMethod]
    public void HistoryFoldsAtTheLiveBoundaryWithoutOverflowOrChangingTheNewestTimestamp()
    {
        LogEntry old = new(DateTimeOffset.UnixEpoch, "remote", "INFO", "same", RepeatCount: int.MaxValue);
        LogEntry live = old with { Timestamp = old.Timestamp.AddSeconds(1), Level = "info", RepeatCount = 1 };
        BoundedLogBuffer buffer = BoundedLogBuffer.WithInitialHistory(2);
        buffer.Add(live);
        long id = buffer.Snapshot()[0].Sequence;
        buffer.PrependInitialHistory([old with { Message = "first" }, old]);
        buffer.Add(live);
        Assert.AreEqual(live with { Sequence = id, RepeatCount = int.MaxValue }, buffer.Snapshot()[1]);
        Assert.AreEqual("first", buffer.Snapshot()[0].Message);
        buffer = BoundedLogBuffer.WithInitialHistory(2);
        buffer.Clear();
        buffer.Add(live);
        buffer.PrependInitialHistory([old]);
        Assert.AreEqual(1, buffer.Snapshot().Single().RepeatCount);
    }

    [TestMethod]
    public void BoundedLogBufferFoldsAdjacentIdenticalLines()
    {
        BoundedLogBuffer buffer = new BoundedLogBuffer(2);
        buffer.Add(new LogEntry(DateTimeOffset.UtcNow, "mihomo", "info", "same"));
        buffer.Add(new LogEntry(DateTimeOffset.UtcNow, "mihomo", "info", "same"));
        buffer.Add(new LogEntry(DateTimeOffset.UtcNow, "mihomo", "error", "different"));

        IReadOnlyList<LogEntry> snapshot = buffer.Snapshot();
        Assert.AreEqual(2, snapshot.Count);
        Assert.AreEqual(2, snapshot[0].RepeatCount);
        Assert.AreEqual("different", snapshot[1].Message);
    }

    [TestMethod]
    public void BoundedLogBufferReusesSnapshotUntilChanged()
    {
        BoundedLogBuffer buffer = new BoundedLogBuffer(2);

        IReadOnlyList<LogEntry> first = buffer.Snapshot();
        IReadOnlyList<LogEntry> second = buffer.Snapshot();

        Assert.AreSame(first, second);
        buffer.Add(new LogEntry(DateTimeOffset.UtcNow, "mihomo", "info", "new"));
        IReadOnlyList<LogEntry> changed = buffer.Snapshot();

        Assert.AreNotSame(first, changed);
        Assert.AreSame(changed, buffer.Snapshot());
    }

    [TestMethod]
    public void MihomoDataParserReadsMemoryAndTunState()
    {
        using JsonDocument document = JsonDocument.Parse(
            "{\"inuse\": 4096, \"allow-lan\": true, \"ipv6\": false, \"tun\": {\"enable\": true}}");

        Assert.AreEqual(4096, MihomoDataParser.ParseMemoryBytes(document));
        Assert.AreEqual(true, MihomoDataParser.ParseAllowLan(document));
        Assert.AreEqual(false, MihomoDataParser.ParseIpv6(document));
        Assert.AreEqual(true, MihomoDataParser.ParseTunEnabled(document));
    }

    [TestMethod]
    public void MihomoDataParserPreservesZeroTrafficTotals()
    {
        using JsonDocument document = JsonDocument.Parse(
            "{\"upTotal\":0,\"downTotal\":0,\"up\":128,\"down\":256}");

        TrafficSnapshot traffic = MihomoDataParser.ParseTraffic(document);

        Assert.AreEqual(0, traffic.UploadBytes);
        Assert.AreEqual(0, traffic.DownloadBytes);
        Assert.AreEqual(128, traffic.UploadBytesPerSecond);
        Assert.AreEqual(256, traffic.DownloadBytesPerSecond);
    }

    [TestMethod]
    public async Task RefreshWithoutRuleAndProviderDataSkipsTheirEndpoints()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        await runtime.RefreshControllerDataForTestingAsync();
        while (handler.RequestedPaths.TryDequeue(out _))
        {
        }

        await runtime.RefreshControllerDataForTestingAsync(includeRulesAndProviders: false);

        Assert.IsFalse(
            handler.RequestedPaths.Any(path => path is "/rules" or "/providers/proxies" or "/providers/rules"));
        Assert.IsTrue(handler.RequestedPaths.Any(path => path == "/traffic"));
        Assert.IsTrue(handler.RequestedPaths.Any(path => path == "/connections"));
    }

    [TestMethod]
    public async Task LocalCacheCommandsPublishFreshSnapshotAfterCompletion()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        await runtime.RefreshControllerDataForTestingAsync();
        long legacyUpload = -1;
        long appUpload = -1;
        runtime.SnapshotChanged += (_, snapshot) => Interlocked.Exchange(ref legacyUpload, snapshot.Core.UploadBytes);
        runtime.AppSnapshotChanged += (_, snapshot) =>
            Interlocked.Exchange(ref appUpload, snapshot.ActiveController.Status?.UploadBytes ?? -1);

        for (int sequence = 0; sequence < 8; sequence++)
        {
            for (int step = 0; step < 3; step++)
            {
                bool dns = (sequence & (1 << step)) != 0;
                string command = dns ? "/cache/dns/flush" : "/cache/fakeip/flush";
                handler.RequestedPaths.Clear();
                long expected = ++handler.UploadTotal;
                if (dns) { await runtime.ClearDnsCacheAsync(); }
                else { await runtime.ClearFakeIpCacheAsync(); }

                string[] pathsSent = handler.RequestedPaths.ToArray();
                Assert.AreEqual(command, pathsSent[0]);
                Assert.AreEqual(1, pathsSent.Count(path => path.StartsWith("/cache/", StringComparison.Ordinal)));
                foreach (string query in new[] { "/version", "/configs", "/traffic" })
                {
                    CollectionAssert.Contains(pathsSent, query);
                }
                Assert.AreEqual(expected, Interlocked.Read(ref legacyUpload), $"Legacy snapshot at {sequence}/{step}");
                Assert.AreEqual(expected, Interlocked.Read(ref appUpload), $"Desktop snapshot at {sequence}/{step}");
            }
        }
    }

    [TestMethod]
    public async Task UnchangedControllerDataReusesListSnapshots()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        await runtime.RefreshControllerDataForTestingAsync();
        RuntimeSnapshot first = runtime.Snapshot;

        await runtime.RefreshControllerDataForTestingAsync();
        RuntimeSnapshot second = runtime.Snapshot;

        Assert.AreSame(first.ProxyGroups, second.ProxyGroups);
        Assert.AreSame(first.ProxyNodes, second.ProxyNodes);
        Assert.AreSame(first.Connections, second.Connections);
        Assert.AreSame(first.Rules, second.Rules);
        Assert.AreSame(first.Providers, second.Providers);
        Assert.AreSame(first.RuleProviders, second.RuleProviders);
        Assert.AreSame(first.Logs, second.Logs);
    }

    [TestMethod]
    public async Task PublishDoesNotHoldGateWhileInvokingSubscribers()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        TaskCompletionSource<bool> firstHandlerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim releaseHandler = new();
        int invocations = 0;

        try
        {
            runtime.SnapshotChanged += (_, _) =>
            {
                if (Interlocked.Increment(ref invocations) == 1)
                {
                    firstHandlerEntered.TrySetResult(true);
                    releaseHandler.Wait();
                }
            };

            Task first = Task.Run(() => runtime.ClearLogs());
            await firstHandlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // The first subscriber is still blocked; a concurrent publish must not
            // wait on it. Pre-fix this second publish deadlocked on _publishGate.
            await Task.Run(() => runtime.ClearLogs()).WaitAsync(TimeSpan.FromSeconds(10));

            releaseHandler.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseHandler.Set();
        }
    }

    [TestMethod]
    public async Task MutationsWithoutControllerSessionFailInsteadOfReportingSuccess()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.ClearDnsCacheAsync());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.ClearFakeIpCacheAsync());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.CloseAllConnectionsAsync());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.CloseConnectionAsync("connection-id"));
    }
}
