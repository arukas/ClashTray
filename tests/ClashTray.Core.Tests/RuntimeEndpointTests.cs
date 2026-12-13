using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed partial class RuntimeEndpointTests
{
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
}
