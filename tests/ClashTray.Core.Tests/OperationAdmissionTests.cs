using ClashTray.Contracts;
using System.Text.Json;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class OperationAdmissionTests
{
    private static readonly int[] LatestWinsExpectedExecutionOrder = [1, 2];

    [TestMethod]
    public async Task BooleanSingleFlightSharesSameTargetAndRejectsOppositeTarget()
    {
        BooleanSingleFlight<int> singleFlight = new("TUN");
        TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int invocationCount = 0;

        Task<int>[] requests = Enumerable.Range(0, 20)
            .Select(_ => singleFlight.RequestAsync(
                target: true,
                async (_, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref invocationCount) == 1)
                    {
                        entered.TrySetResult(true);
                    }

                    await release.Task.WaitAsync(cancellationToken);
                    return 42;
                }))
            .ToArray();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsExactlyAsync<OperationBusyException>(
            () => singleFlight.RequestAsync(
                target: false,
                (_, _) => Task.FromResult(7)));

        release.TrySetResult(true);
        int[] results = await Task.WhenAll(requests);

        Assert.AreEqual(1, Volatile.Read(ref invocationCount));
        CollectionAssert.AreEqual(Enumerable.Repeat(42, 20).ToArray(), results);
        Assert.IsFalse(singleFlight.IsBusy);
    }

    [TestMethod]
    public async Task BooleanSingleFlightReleasesAfterFailureAndCancellation()
    {
        BooleanSingleFlight<int> singleFlight = new("operation");
        int invocationCount = 0;

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => singleFlight.RequestAsync(
                target: true,
                (_, _) =>
                {
                    Interlocked.Increment(ref invocationCount);
                    return Task.FromException<int>(new InvalidOperationException("failed"));
                }));
        Assert.IsFalse(singleFlight.IsBusy);

        using CancellationTokenSource cancellation = new();
        TaskCompletionSource<bool> cancellationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int> cancelled = singleFlight.RequestAsync(
            target: false,
            async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref invocationCount);
                cancellationEntered.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            },
            cancellation.Token);
        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled);
        // Caller-side cancellation is observed immediately; the operation's own
        // teardown completes asynchronously afterwards, so wait for idle before
        // asserting the released state.
        await singleFlight.WaitForIdleAsync(TimeSpan.FromSeconds(2));
        Assert.IsFalse(singleFlight.IsBusy);

        int result = await singleFlight.RequestAsync(
            target: true,
            (_, _) =>
            {
                Interlocked.Increment(ref invocationCount);
                return Task.FromResult(9);
            });

        Assert.AreEqual(9, result);
        Assert.AreEqual(3, Volatile.Read(ref invocationCount));
    }

    [TestMethod]
    public async Task LatestWinsKeepsOnlyFirstInFlightAndLastPendingIntent()
    {
        LatestWinsOperation<ProxyMode> latest = new("mode");
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<ProxyMode> executed = [];
        int active = 0;
        int maximumActive = 0;

        async Task<ProxyMode> ExecuteAsync(ProxyMode mode, CancellationToken cancellationToken)
        {
            int current = Interlocked.Increment(ref active);
            InterlockedExtensions.Max(ref maximumActive, current);
            lock (executed)
            {
                executed.Add(mode);
            }

            if (executed.Count == 1)
            {
                firstEntered.TrySetResult(true);
                await releaseFirst.Task.WaitAsync(cancellationToken);
            }

            Interlocked.Decrement(ref active);
            return mode;
        }

        Task<ProxyMode> first = latest.RequestAsync(ProxyMode.Rule, ExecuteAsync);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<ProxyMode> second = latest.RequestAsync(ProxyMode.Global, ExecuteAsync);
        Task<ProxyMode> third = latest.RequestAsync(ProxyMode.Direct, ExecuteAsync);
        Task<ProxyMode> fourth = latest.RequestAsync(ProxyMode.Rule, ExecuteAsync);

        releaseFirst.TrySetResult(true);
        Assert.AreEqual(ProxyMode.Rule, await first);
        await Assert.ThrowsExactlyAsync<OperationSupersededException>(() => second);
        await Assert.ThrowsExactlyAsync<OperationSupersededException>(() => third);
        Assert.AreEqual(ProxyMode.Rule, await fourth);

        CollectionAssert.AreEqual(new[] { ProxyMode.Rule, ProxyMode.Rule }, executed);
        Assert.AreEqual(1, Volatile.Read(ref maximumActive));
        Assert.IsFalse(latest.IsBusy);
    }

    [TestMethod]
    public async Task CanceledPendingIntentDoesNotCancelTheInFlightCaller()
    {
        LatestWinsOperation<int> latest = new("mode");
        TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> first = latest.RequestAsync(
            1,
            async (_, _) =>
            {
                entered.TrySetResult(true);
                await release.Task;
                return 1;
            });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        using CancellationTokenSource pendingCancellation = new();
        Task<int> pending = latest.RequestAsync(
            2,
            (_, _) => Task.FromResult(2),
            pendingCancellation.Token);
        await pendingCancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);

        release.TrySetResult(true);
        Assert.AreEqual(1, await first);
        Assert.IsTrue(SpinWait.SpinUntil(() => !latest.IsBusy, TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task LatestWinsPendingIntentDoesNotInheritSupersededCancellation()
    {
        LatestWinsOperation<int> latest = new("intent");
        using CancellationTokenSource firstCancellation = new();
        TaskCompletionSource<bool> firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        List<int> executed = [];

        async Task<int> ExecuteAsync(int value, CancellationToken cancellationToken)
        {
            executed.Add(value);
            if (value == 1)
            {
                firstEntered.TrySetResult(true);
                await releaseFirst.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }

            return value;
        }

        Task<int> first = latest.RequestAsync(1, ExecuteAsync, firstCancellation.Token);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<int> pending = latest.RequestAsync(2, ExecuteAsync, CancellationToken.None);
        await firstCancellation.CancelAsync();
        releaseFirst.TrySetResult(true);

        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        Assert.AreEqual(2, await pending);
        CollectionAssert.AreEqual(LatestWinsExpectedExecutionOrder, executed);
        Assert.IsTrue(SpinWait.SpinUntil(() => !latest.IsBusy, TimeSpan.FromSeconds(2)));
    }

    [TestMethod]
    public async Task LatestWinsDrainsNewIntentAfterCanceledPendingPromotion()
    {
        for (int iteration = 0; iteration < 100; iteration++)
        {
            LatestWinsOperation<int> latest = new("intent");
            TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<int> first = latest.RequestAsync(
                1,
                async (value, _) =>
                {
                    entered.TrySetResult(true);
                    await release.Task;
                    return value;
                });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using CancellationTokenSource pendingCancellation = new();
            Task<int> canceledPending = latest.RequestAsync(
                2,
                static (value, _) => Task.FromResult(value),
                pendingCancellation.Token);
            await pendingCancellation.CancelAsync();
            release.TrySetResult(true);

            Task<int> newest = Task.Run(async () =>
            {
                await Task.Yield();
                return await latest.RequestAsync(
                    3,
                    static (value, _) => Task.FromResult(value));
            });

            Assert.AreEqual(1, await first.WaitAsync(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<OperationCanceledException>(() => canceledPending);
            Assert.AreEqual(3, await newest.WaitAsync(TimeSpan.FromSeconds(2)));
            // The caller task completes before the operation teardown clears
            // _running; wait for the teardown instead of asserting instantly.
            Assert.IsTrue(SpinWait.SpinUntil(() => !latest.IsBusy, TimeSpan.FromSeconds(2)));
        }
    }

    [TestMethod]
    public async Task CleanupOwnershipWaitsForAdmittedOperationAndRejectsNewWork()
    {
        using OperationGate gate = new();
        using OperationGate.Lease active = await gate.AcquireAsync();
        gate.BeginQuiescing();

        Task<OperationGate.Lease> pending = gate.AcquireCleanupOwnershipAsync();
        Assert.IsFalse(pending.IsCompleted);
        active.Dispose();
        using OperationGate.Lease cleanup = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsExactlyAsync<RuntimeQuiescingException>(() => gate.AcquireAsync());
        Assert.IsNull(gate.TryAcquire());
    }

    [TestMethod]
    public async Task DisposingAnOldLeaseTwiceNeverReleasesItsSuccessor()
    {
        using OperationGate gate = new();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => gate.AcquireCleanupOwnershipAsync());
        using OperationGate.Lease first = await gate.AcquireAsync();
        first.Dispose();
        using OperationGate.Lease? second = gate.TryAcquire();
        Assert.IsNotNull(second);
        first.Dispose();
        Assert.IsNull(gate.TryAcquire());
        second.Dispose();
        using OperationGate.Lease? third = gate.TryAcquire();
        Assert.IsNotNull(third);
    }

    [TestMethod]
    public async Task SharedAdmissionsRunConcurrently()
    {
        using OperationGate gate = new();
        OperationGate.Lease first = await gate.AcquireSharedAsync();
        Task<OperationGate.Lease> second = gate.AcquireSharedAsync();
        OperationGate.Lease secondLease = await second.WaitAsync(TimeSpan.FromSeconds(2));
        secondLease.Dispose();
        first.Dispose();
    }

    [TestMethod]
    public async Task ExclusiveAdmissionWaitsForSharedHolders()
    {
        using OperationGate gate = new();
        OperationGate.Lease shared = await gate.AcquireSharedAsync();
        Task<OperationGate.Lease> exclusive = gate.AcquireAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Drain);
        Assert.IsFalse(exclusive.IsCompleted);

        shared.Dispose();
        using OperationGate.Lease exclusiveLease = await exclusive.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task SharedAdmissionWaitsForExclusiveHolder()
    {
        using OperationGate gate = new();
        OperationGate.Lease exclusive = await gate.AcquireAsync();
        Task<OperationGate.Lease> shared = gate.AcquireSharedAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Shared);
        Assert.IsFalse(shared.IsCompleted);

        exclusive.Dispose();
        using OperationGate.Lease sharedLease = await shared.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task WaitingExclusiveBlocksNewSharedAdmissions()
    {
        using OperationGate gate = new();
        OperationGate.Lease firstShared = await gate.AcquireSharedAsync();
        Task<OperationGate.Lease> exclusive = gate.AcquireAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Drain);
        Assert.IsFalse(exclusive.IsCompleted);

        Task<OperationGate.Lease> secondShared = gate.AcquireSharedAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Shared);
        Assert.IsFalse(secondShared.IsCompleted);

        firstShared.Dispose();
        OperationGate.Lease exclusiveLease = await exclusive.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(gate.PendingSignalsForTesting.Shared);
        Assert.IsFalse(secondShared.IsCompleted);

        exclusiveLease.Dispose();
        using OperationGate.Lease secondSharedLease = await secondShared.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task QuiescingWakesPendingSharedAdmission()
    {
        using OperationGate gate = new();
        OperationGate.Lease exclusive = await gate.AcquireAsync();
        Task<OperationGate.Lease> pendingShared = gate.AcquireSharedAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Shared);
        Assert.IsFalse(pendingShared.IsCompleted);

        gate.BeginQuiescing();
        await Assert.ThrowsExactlyAsync<RuntimeQuiescingException>(
            () => pendingShared.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsExactlyAsync<RuntimeQuiescingException>(() => gate.AcquireSharedAsync());
        exclusive.Dispose();
    }

    [TestMethod]
    public async Task CleanupWaitsForEveryDistinctLeaseInAnyReleaseOrder()
    {
        foreach (int first in Enumerable.Range(0, 3))
        {
            foreach (int second in Enumerable.Range(0, 3).Where(i => i != first))
            {
                using OperationGate gate = new();
                using OperationGate.Lease a = await gate.AcquireSharedAsync();
                using OperationGate.Lease b = await gate.AcquireSharedAsync();
                using OperationGate.Lease c = await gate.AcquireSharedAsync();
                OperationGate.Lease[] leases = [a, b, c];
                gate.BeginQuiescing();
                Task<OperationGate.Lease> cleanup = gate.AcquireCleanupOwnershipAsync();
                foreach (int index in new[] { first, second, 3 - first - second })
                {
                    await Assert.ThrowsExactlyAsync<RuntimeQuiescingException>(() => gate.AcquireSharedAsync());
                    await Assert.ThrowsExactlyAsync<RuntimeQuiescingException>(() => gate.AcquireAsync());
                    Assert.IsFalse(cleanup.IsCompleted);
                    leases[index].Dispose();
                    leases[index].Dispose();
                }
                using OperationGate.Lease owner = await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
    }

    [TestMethod]
    public async Task EveryToggleBurstJoinsOnlyTheOriginalTargetUntilCompletion()
    {
        for (int mask = 0; mask < 16; mask++)
        {
            BooleanSingleFlight<bool> toggle = new("TUN");
            TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            bool target = (mask & 1) != 0;
            List<Task<bool>> joined = [toggle.RequestAsync(target, (_, _) => release.Task)];
            try
            {
                for (int i = 1; i < 4; i++)
                {
                    bool next = (mask & (1 << i)) != 0;
                    Task<bool> Send() => toggle.RequestAsync(next, static (_, _) => throw new AssertFailedException("Duplicate dispatch"));
                    if (next == target) { joined.Add(Send()); }
                    else { await Assert.ThrowsExactlyAsync<OperationBusyException>(Send); }
                }
                Assert.IsTrue(joined.TrueForAll(task => !task.IsCompleted));
            }
            finally
            {
                release.TrySetResult(target);
            }
            foreach (Task<bool> call in joined) { Assert.AreEqual(target, await call.WaitAsync(TimeSpan.FromSeconds(2))); }
            Assert.AreEqual(!target, await toggle.RequestAsync(!target, static (value, _) => Task.FromResult(value)));
        }
    }

    [TestMethod]
    public async Task CleanupOwnershipWaitsForSharedHolders()
    {
        using OperationGate gate = new();
        OperationGate.Lease shared = await gate.AcquireSharedAsync();
        gate.BeginQuiescing();

        Task<OperationGate.Lease> cleanup = gate.AcquireCleanupOwnershipAsync();
        Assert.IsTrue(gate.PendingSignalsForTesting.Drain);
        Assert.IsFalse(cleanup.IsCompleted);

        shared.Dispose();
        using OperationGate.Lease cleanupLease = await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task CleanupOwnershipTimeoutCoversSharedDrainAndReleasesAdmissionLane()
    {
        using OperationGate gate = new();
        OperationGate.Lease shared = await gate.AcquireSharedAsync();
        gate.BeginQuiescing();

        Task<OperationGate.Lease> cleanup = gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromMilliseconds(75));

        try
        {
            Task completed = await Task.WhenAny(cleanup, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.AreSame(cleanup, completed, "The deadline must include draining admitted readers.");
            await Assert.ThrowsExactlyAsync<TimeoutException>(async () =>
            {
                using OperationGate.Lease unexpectedLease = await cleanup;
            });
        }
        finally
        {
            shared.Dispose();

            // On the pre-fix implementation the wait survives its advertised
            // timeout and acquires ownership after this reader leaves. Release
            // that late lease so the failing regression test does not strand
            // the gate or poison the next assertion.
            if (!cleanup.IsCompleted)
            {
                try
                {
                    using OperationGate.Lease lateLease = await cleanup.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException)
                {
                    Assert.Fail("The cleanup waiter did not settle after its reader was released.");
                }
            }
            else if (cleanup.IsCompletedSuccessfully)
            {
                (await cleanup).Dispose();
            }
        }

        using OperationGate.Lease nextCleanup = await gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromSeconds(1));
    }
    [TestMethod]
    public async Task CleanupOwnershipTimeoutWhileWaitingForExclusiveHolderReleasesWaiter()
    {
        using OperationGate gate = new();
        OperationGate.Lease exclusive = await gate.AcquireAsync();
        gate.BeginQuiescing();

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromMilliseconds(75)));

        exclusive.Dispose();
        using OperationGate.Lease retry = await gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromSeconds(1));
    }

    [TestMethod]
    public async Task CleanupOwnershipExternalCancellationWhileDrainingReleasesAdmissionLane()
    {
        using OperationGate gate = new();
        OperationGate.Lease shared = await gate.AcquireSharedAsync();
        gate.BeginQuiescing();
        using CancellationTokenSource cancellation = new();
        Task<OperationGate.Lease> cleanup = gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromSeconds(2),
            cancellation.Token);

        Assert.IsTrue(gate.PendingSignalsForTesting.Drain);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cleanup);

        shared.Dispose();
        using OperationGate.Lease retry = await gate.AcquireCleanupOwnershipAsync(
            TimeSpan.FromSeconds(1));
    }

    [TestMethod]
    public async Task BoundedCleanupStepReportsUnresponsiveWorkWithoutReleasingItsResource()
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromMilliseconds(75));
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int resourceReleased = 0;

        BoundedCleanupStepResult result = await BoundedCleanupStepRunner.RunAsync(
            async _ =>
            {
                try
                {
                    await release.Task;
                }
                finally
                {
                    Interlocked.Exchange(ref resourceReleased, 1);
                }
            },
            deadline.Token);

        Assert.IsFalse(result.IsSettled);
        Assert.IsInstanceOfType<OperationCanceledException>(result.Failure);
        Assert.IsFalse(result.IncompleteOperation!.IsCompleted);
        Assert.AreEqual(0, Volatile.Read(ref resourceReleased));

        release.TrySetResult(true);
        await result.IncompleteOperation;
        Assert.AreEqual(1, Volatile.Read(ref resourceReleased));
    }

    [TestMethod]
    public async Task BoundedCleanupCanWaitForPreparationDeadlineAndKeepOperationBudgetAlive()
    {
        using CancellationTokenSource preparationDeadline = new(TimeSpan.FromMilliseconds(75));
        using CancellationTokenSource operationDeadline = new(TimeSpan.FromSeconds(2));
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<CancellationToken> startedWith = new(TaskCreationOptions.RunContinuationsAsynchronously);

        BoundedCleanupStepResult result = await BoundedCleanupStepRunner.RunAsync(
            async operationToken =>
            {
                startedWith.TrySetResult(operationToken);
                await release.Task;
            },
            preparationDeadline.Token,
            operationDeadline.Token);

        Assert.IsTrue(startedWith.Task.IsCompleted);
        CancellationToken startedOperationToken = await startedWith.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.IsFalse(startedOperationToken.IsCancellationRequested);
        Assert.IsFalse(result.IsSettled);
        Assert.IsInstanceOfType<OperationCanceledException>(result.Failure);
        Assert.IsFalse(result.IncompleteOperation!.IsCompleted);

        release.TrySetResult(true);
        await result.IncompleteOperation;
        Assert.IsFalse(operationDeadline.IsCancellationRequested);
    }
    [TestMethod]
    public async Task WaitForIdleTracksSharedHolders()
    {
        using OperationGate gate = new();
        OperationGate.Lease shared = await gate.AcquireSharedAsync();
        Task idle = gate.WaitForIdleAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(gate.PendingSignalsForTesting.Idle);
        Assert.IsFalse(idle.IsCompleted);

        shared.Dispose();
        await idle;
    }

    [TestMethod]
    public async Task SingleFlightSharesDuplicateDelayProbe()
    {
        SingleFlightOperation<int> singleFlight = new("delay");
        TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int invocationCount = 0;

        Task<int> first = singleFlight.RequestAsync(async cancellationToken =>
        {
            Interlocked.Increment(ref invocationCount);
            entered.TrySetResult(true);
            await release.Task.WaitAsync(cancellationToken);
            return 123;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Task<int> duplicate = singleFlight.RequestAsync(_ => Task.FromResult(999));

        release.TrySetResult(true);
        Assert.AreEqual(123, await first);
        Assert.AreEqual(123, await duplicate);
        Assert.AreEqual(1, Volatile.Read(ref invocationCount));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task EverySubsetOfCanceledWaitersPreservesTheSharedOperation(bool booleanTarget, bool cancelWhenEmpty)
    {
        for (int canceled = 0; canceled < 16; canceled++)
        {
            SingleFlightOperation<int> single = new("delay", cancelWhenEmpty);
            BooleanSingleFlight<int> toggle = new("TUN", cancelWhenEmpty);
            Task<int> Request(Func<CancellationToken, Task<int>> action, CancellationToken token = default) =>
                booleanTarget ? toggle.RequestAsync(true, (_, lifetime) => action(lifetime), token) : single.RequestAsync(action, token);

            using CancellationTokenSource first = new();
            using CancellationTokenSource second = new();
            using CancellationTokenSource third = new();
            using CancellationTokenSource fourth = new();
            CancellationTokenSource[] callers = [first, second, third, fourth];
            TaskCompletionSource<int> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken shared = default;
            int starts = 0;
            Task<int>[] requests = callers.Select(caller => Request(lifetime =>
            {
                Interlocked.Increment(ref starts);
                shared = lifetime;
                return release.Task;
            }, caller.Token)).ToArray();

            for (int i = 0; i < requests.Length; i++)
            {
                if ((canceled & (1 << i)) == 0) { continue; }
                await callers[i].CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => requests[i]);
            }

            bool retired = cancelWhenEmpty && canceled == 15;
            Assert.AreEqual(retired, shared.IsCancellationRequested);
            Task<int> next = Request(_ => { Interlocked.Increment(ref starts); return Task.FromResult(2); });
            Assert.AreEqual(1, Volatile.Read(ref starts));
            release.SetResult(1);
            Assert.AreEqual(retired ? 2 : 1, await next.WaitAsync(TimeSpan.FromSeconds(5)));
            for (int i = 0; i < requests.Length; i++)
            {
                if ((canceled & (1 << i)) == 0) { Assert.AreEqual(1, await requests[i]); }
            }
            Assert.AreEqual(retired ? 2 : 1, Volatile.Read(ref starts));
            Assert.IsFalse(booleanTarget ? toggle.IsBusy : single.IsBusy);
        }
    }

    [TestMethod]
    public void TunConfigurationValidationUsesEffectiveAddressSources()
    {
        using JsonDocument explicitInvalid = JsonDocument.Parse(
            "{\"tun\":{\"enable\":true,\"inet4-address\":[\"not-a-cidr\"]}} ");
        MihomoTunConfiguration invalid = MihomoDataParser.ParseTunConfiguration(explicitInvalid);
        Assert.IsTrue(invalid.HasExplicitAddress);
        Assert.IsFalse(invalid.HasValidAddress);
        Assert.IsFalse(invalid.CanProduceInterfaceAddress);

        using JsonDocument fakeIpDerived = JsonDocument.Parse(
            "{\"tun\":{\"enable\":true,\"inet4-address\":[\"not-a-cidr\"],\"dns-hijack\":[\"any:53\"]},\"dns\":{\"fake-ip-range\":\"198.18.0.1/16\"}} ");
        MihomoTunConfiguration derived = MihomoDataParser.ParseTunConfiguration(fakeIpDerived);
        Assert.IsTrue(derived.HasFakeIpRange);
        Assert.IsTrue(derived.CanProduceInterfaceAddress);
        Assert.IsTrue(derived.RequiresDnsHealth);

        using JsonDocument manualRoute = JsonDocument.Parse(
            "{\"tun\":{\"enable\":true,\"auto-route\":false,\"dns-hijack\":[\"any:53\"]}} ");
        MihomoTunConfiguration manual = MihomoDataParser.ParseTunConfiguration(manualRoute);
        Assert.IsFalse(manual.RequiresDnsHealth);
    }

    private static class InterlockedExtensions
    {
        public static void Max(ref int location, int value)
        {
            while (true)
            {
                int current = Volatile.Read(ref location);
                if (value <= current
                    || Interlocked.CompareExchange(ref location, value, current) == current)
                {
                    return;
                }
            }
        }
    }
}
