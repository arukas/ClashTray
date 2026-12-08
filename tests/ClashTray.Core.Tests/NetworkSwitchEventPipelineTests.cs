using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
[SuppressMessage(
    "Reliability",
    "CA2000:Dispose objects before losing scope",
    Justification = "NetworkSwitchEventPipeline owns and asynchronously disposes the injected context source.")]
public sealed class NetworkSwitchEventPipelineTests
{
    [TestMethod]
    public async Task RapidNetworkEventsProduceOnlyTheLatestStableDecision()
    {
        ManualTestClock time = new ManualTestClock();
        // Context timestamps use the same virtual clock as the pipeline so the
        // policy engine's cooldown comparison is deterministic.
        TestNetworkContextSource source = new TestNetworkContextSource(CreateContext(0, stable: false, observedAtUtc: time.GetUtcNow()));
        List<long> executedRevisions = [];
        TaskCompletionSource<NetworkSwitchDecision> switching =
            new TaskCompletionSource<NetworkSwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using NetworkSwitchEventPipeline pipeline = CreatePipeline(
            source,
            (decision, _) =>
            {
                executedRevisions.Add(decision.NetworkRevision);
                switching.TrySetResult(decision);
                return Task.FromResult(new NetworkSwitchExecutionResult(true, true));
            },
            time);

        await pipeline.StartAsync();
        await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 0);

        // Both events land before any virtual debounce elapses, so the first
        // revision can never reach execution on any machine speed.
        source.Publish(CreateContext(1, "Home", observedAtUtc: time.GetUtcNow()));
        source.Publish(CreateContext(2, "Office", observedAtUtc: time.GetUtcNow()));
        await AdvanceUntilAsync(time, () => switching.Task.IsCompleted);

        NetworkSwitchDecision decision = await switching.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(2, decision.NetworkRevision);
        Assert.AreEqual("office", decision.TargetConfigurationId);
        Assert.AreEqual(1, executedRevisions.Count);
        Assert.AreEqual(2L, executedRevisions[0]);
    }

    [TestMethod]
    public async Task AttemptedSwitchStartsCooldownAndBlocksTheNextRevision()
    {
        ManualTestClock time = new ManualTestClock();
        TestNetworkContextSource source = new TestNetworkContextSource(CreateContext(0, stable: false, observedAtUtc: time.GetUtcNow()));
        ConcurrentQueue<NetworkSwitchDecision> decisions = new();
        List<long> executedRevisions = [];
        TaskCompletionSource<NetworkSwitchDecision> firstSwitch =
            new TaskCompletionSource<NetworkSwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<NetworkSwitchDecision> cooldown =
            new TaskCompletionSource<NetworkSwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using NetworkSwitchEventPipeline pipeline = CreatePipeline(
            source,
            (decision, _) =>
            {
                executedRevisions.Add(decision.NetworkRevision);
                if (decision.NetworkRevision == 1) { firstSwitch.TrySetResult(decision); }
                return Task.FromResult(new NetworkSwitchExecutionResult(true, true));
            },
            time);
        pipeline.DecisionChanged += (_, decision) =>
        {
            decisions.Enqueue(decision);
            if (decision.NetworkRevision == 2 && decision.State == NetworkSwitchState.CoolingDown)
            {
                cooldown.TrySetResult(decision);
            }
        };

        await pipeline.StartAsync();
        await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 0);
        source.Publish(CreateContext(1, "Home", observedAtUtc: time.GetUtcNow()));
        await AdvanceUntilAsync(time, () => firstSwitch.Task.IsCompleted);
        await firstSwitch.Task.WaitAsync(TimeSpan.FromSeconds(2));
        source.Publish(CreateContext(2, "Office", observedAtUtc: time.GetUtcNow()));
        await AdvanceUntilAsync(time, () => cooldown.Task.IsCompleted);

        NetworkSwitchDecision cooldownDecision = await cooldown.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(NetworkSwitchReason.CoolingDown, cooldownDecision.Reason);
        Assert.AreEqual(1, executedRevisions.Count);
        Assert.AreEqual(1L, executedRevisions[0]);
        Assert.IsTrue(decisions.Count >= 2);
    }

    [TestMethod]
    public async Task ManualOverrideAppliesOnlyToItsNetworkRevision()
    {
        TestNetworkContextSource source = new TestNetworkContextSource(CreateContext(0, stable: false));
        ConcurrentQueue<NetworkSwitchDecision> decisions = new();
        TaskCompletionSource<NetworkSwitchDecision> manual =
            new TaskCompletionSource<NetworkSwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<NetworkSwitchDecision> switched =
            new TaskCompletionSource<NetworkSwitchDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using NetworkSwitchEventPipeline pipeline = CreatePipeline(
            source,
            (decision, _) =>
            {
                switched.TrySetResult(decision);
                return Task.FromResult(new NetworkSwitchExecutionResult(true, true));
            });
        pipeline.DecisionChanged += (_, decision) =>
        {
            decisions.Enqueue(decision);
            if (decision.NetworkRevision == 1 && decision.State == NetworkSwitchState.ManualOverride)
            {
                manual.TrySetResult(decision);
            }
        };

        await pipeline.StartAsync();
        pipeline.SetManualOverride("manual", 1);
        source.Publish(CreateContext(1, "Home"));
        NetworkSwitchDecision manualDecision = await manual.Task.WaitAsync(TimeSpan.FromSeconds(2));

        source.Publish(CreateContext(2, "Home"));
        NetworkSwitchDecision switchedDecision = await switched.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(NetworkSwitchReason.ManualOverride, manualDecision.Reason);
        Assert.AreEqual(2, switchedDecision.NetworkRevision);
        Assert.AreEqual(NetworkSwitchDecisionKind.SwitchToMappedConfiguration, switchedDecision.Kind);
        Assert.IsTrue(decisions.Any(decision => decision.NetworkRevision == 2));
    }

    [TestMethod]
    public async Task EveryDeliveryOrderPreservesTheNewestNetworkAndItsManualOverride()
    {
        int[][] orders = [[1, 2, 3], [1, 3, 2], [2, 1, 3], [2, 3, 1], [3, 1, 2], [3, 2, 1]];
        foreach (int[] order in orders)
        {
            ManualTestClock time = new();
            TestNetworkContextSource source = new(CreateContext(0, stable: false, observedAtUtc: time.GetUtcNow()));
            List<long> executed = [];
            await using NetworkSwitchEventPipeline pipeline = CreatePipeline(source, (decision, _) =>
            {
                executed.Add(decision.NetworkRevision);
                return Task.FromResult(new NetworkSwitchExecutionResult(true, true));
            }, time);
            await pipeline.StartAsync();
            await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 0);
            foreach (int revision in order)
            {
                source.Publish(CreateContext(revision, revision == 3 ? "Office" : "Home", observedAtUtc: time.GetUtcNow()));
            }
            Assert.AreEqual(3L, pipeline.LatestContext?.Revision, string.Join(',', order));
            pipeline.SetManualOverride("manual", 3);
            pipeline.ReevaluateCurrentContext();
            await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 3);
            Assert.AreEqual(NetworkSwitchState.ManualOverride, pipeline.LastDecision!.State);
            Assert.IsEmpty(executed);
        }
    }

    [TestMethod]
    public async Task SupersedingAnInFlightDecisionCancelsOnlyThatDecision()
    {
        foreach (bool manual in new[] { false, true })
        {
            ManualTestClock time = new();
            TestNetworkContextSource source = new(CreateContext(0, stable: false, observedAtUtc: time.GetUtcNow()));
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<long> applied = [];
            TaskCompletionSource latestApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using NetworkSwitchEventPipeline pipeline = CreatePipeline(source, async (decision, token) =>
            {
                if (decision.NetworkRevision == 1)
                {
                    started.TrySetResult();
                    await release.Task;
                }
                token.ThrowIfCancellationRequested();
                applied.Add(decision.NetworkRevision);
                if (decision.NetworkRevision == 2) { latestApplied.SetResult(); }
                return new NetworkSwitchExecutionResult(true, true);
            }, time);
            await pipeline.StartAsync();
            await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 0);
            source.Publish(CreateContext(1, "Home", observedAtUtc: time.GetUtcNow()));
            try
            {
                await AdvanceUntilAsync(time, () => started.Task.IsCompleted);
                if (manual) { pipeline.SetManualOverride("manual", 1); pipeline.ReevaluateCurrentContext(); }
                else { source.Publish(CreateContext(2, "Office", observedAtUtc: time.GetUtcNow())); }
            }
            finally { release.TrySetResult(); }
            await AdvanceUntilAsync(time, () => manual ? pipeline.LastDecision?.State == NetworkSwitchState.ManualOverride
                : latestApplied.Task.IsCompleted || pipeline.LastDecision?.State == NetworkSwitchState.CoolingDown);
            CollectionAssert.AreEqual(manual ? Array.Empty<long>() : new long[] { 2 }, applied.ToArray());
        }
    }

    [TestMethod]
    [DataRow(-3600, 0)]
    [DataRow(0, 0)]
    [DataRow(3600, 0)]
    [DataRow(0, -3600)]
    [DataRow(0, 3600)]
    public async Task LatestNetworkIsAppliedAfterCooldownWithoutAnotherNotification(int sourceClockOffsetSeconds, int wallClockAdjustmentSeconds)
    {
        ManualTestClock time = new();
        TestNetworkContextSource source = new(CreateContext(0, stable: false, observedAtUtc: time.GetUtcNow()));
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<long> applied = [];
        long firstAttempt = 0;
        long secondAttempt = 0;
        await using NetworkSwitchEventPipeline pipeline = CreatePipeline(source, (decision, _) =>
        {
            applied.Add(decision.NetworkRevision);
            if (decision.NetworkRevision == 1) { firstAttempt = time.GetTimestamp(); first.SetResult(); }
            else { secondAttempt = time.GetTimestamp(); second.SetResult(); }
            return Task.FromResult(new NetworkSwitchExecutionResult(true, true));
        }, time);
        await pipeline.StartAsync();
        await AdvanceUntilAsync(time, () => pipeline.LastDecision?.NetworkRevision == 0);
        source.Publish(CreateContext(1, "Home", observedAtUtc: time.GetUtcNow()));
        await AdvanceUntilAsync(time, () => first.Task.IsCompleted && pipeline.LastDecision?.Reason == NetworkSwitchReason.TargetAlreadyActive);
        time.MoveWallClock(TimeSpan.FromSeconds(wallClockAdjustmentSeconds));
        source.Publish(CreateContext(2, "Office", observedAtUtc: time.GetUtcNow().AddSeconds(sourceClockOffsetSeconds)));
        await AdvanceUntilAsync(time, () => second.Task.IsCompleted);
        CollectionAssert.AreEqual(new long[] { 1, 2 }, applied.ToArray());
        double elapsedMs = time.GetElapsedTime(firstAttempt, secondAttempt).TotalMilliseconds;
        Assert.IsTrue(elapsedMs is >= 200 and <= 500, $"Elapsed={elapsedMs} ms");
    }

    private static NetworkSwitchEventPipeline CreatePipeline(
        TestNetworkContextSource source,
        Func<NetworkSwitchDecision, CancellationToken, Task<NetworkSwitchExecutionResult>> handler,
        TimeProvider? timeProvider = null) =>
        new NetworkSwitchEventPipeline(
            source,
            context => new NetworkSwitchPolicyInput(
                true,
                context,
                [
                    new NetworkSwitchRule("home-rule", "Home", "home"),
                    new NetworkSwitchRule("office-rule", "Office", "office")
                ],
                null,
                null,
                new HashSet<string>(["home", "office"], StringComparer.OrdinalIgnoreCase)),
            handler,
            debounce: TimeSpan.FromMilliseconds(60),
            cooldown: TimeSpan.FromMilliseconds(200),
            timeProvider: timeProvider);

    private static async Task AdvanceUntilAsync(ManualTestClock time, Func<bool> condition)
    {
        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (time.HasPendingTimers)
            {
                // The virtual clock only moves while the worker has actually
                // scheduled a debounce/cooldown timer, so advancing can never
                // overrun a state the worker has not reached yet.
                time.Advance(TimeSpan.FromMilliseconds(10));
            }

            await Task.Yield();
        }
    }

    private static NetworkContextSnapshot CreateContext(
        long revision,
        string? ssid = null,
        bool stable = true,
        DateTimeOffset? observedAtUtc = null) =>
        new(
            revision,
            observedAtUtc ?? DateTimeOffset.UtcNow,
            NetworkConnectivityKind.WiFi,
            ssid,
            "wifi-interface",
            NetworkPermissionState.Allowed,
            false,
            stable);
}
