namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SnapshotPublishThrottleTests
{
    [TestMethod]
    public async Task BurstRequestsAreCoalescedToOnePublishPerInterval()
    {
        ManualTestClock clock = new();
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () => Interlocked.Increment(ref publishCount), CancellationToken.None,
            TimeSpan.FromMilliseconds(150), clock);
        await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2));
        List<Task> waiters = [];
        for (int index = 0; index < 100; index++)
        {
            throttle.Queue();
            waiters.Add(throttle.RequestAsync());
        }
        Assert.AreEqual(TimeSpan.FromMilliseconds(150), await clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        clock.Advance(TimeSpan.FromMilliseconds(149));
        Assert.AreEqual(1, Volatile.Read(ref publishCount));
        Assert.IsFalse(waiters.Any(waiter => waiter.IsCompleted));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, Volatile.Read(ref publishCount));
    }

    [TestMethod]
    [DataRow(-365)]
    [DataRow(365)]
    public async Task WallClockChangesDoNotAlterTheMonotonicPublishInterval(int days)
    {
        ManualTestClock clock = new();
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () => Interlocked.Increment(ref publishCount), CancellationToken.None,
            TimeSpan.FromSeconds(1), clock);
        await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2));
        clock.MoveWallClock(TimeSpan.FromDays(days));
        Task pending = throttle.RequestAsync();
        await clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.IsFalse(pending.IsCompleted);
        Assert.AreEqual(1, Volatile.Read(ref publishCount));
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, Volatile.Read(ref publishCount));
    }

    [TestMethod]
    public async Task RequestAsyncCompletesAfterTheQueuedPublish()
    {
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () => Interlocked.Increment(ref publishCount), CancellationToken.None,
            timeProvider: new ManualTestClock());
        await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(1, Volatile.Read(ref publishCount));
    }

    [TestMethod]
    public async Task CancellingOneWaiterDoesNotCancelTheSharedPublish()
    {
        ManualTestClock clock = new();
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () => Interlocked.Increment(ref publishCount), CancellationToken.None,
            TimeSpan.FromSeconds(1), clock);
        await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2));
        using CancellationTokenSource cancellation = new();
        Task canceled = throttle.RequestAsync(cancellation.Token);
        Task survivor = throttle.RequestAsync();
        await clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => canceled);
        Assert.IsFalse(survivor.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await survivor.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, Volatile.Read(ref publishCount));
    }

    [TestMethod]
    public async Task PublishCallbackFailureDoesNotLeaveFutureRequestWaiting()
    {
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () =>
            {
                Interlocked.Increment(ref publishCount);
                throw new InvalidOperationException("synthetic publish failure");
            }, CancellationToken.None, timeProvider: new ManualTestClock());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.AreEqual(1, Volatile.Read(ref publishCount));
        Assert.IsNotNull(throttle.Fault);
    }

    [TestMethod]
    public async Task DisposeCancelsPendingAndFutureRequestsWithoutAnOrphanWaiter()
    {
        ManualTestClock clock = new();
        int publishCount = 0;
        await using SnapshotPublishThrottle throttle = new(
            () => Interlocked.Increment(ref publishCount), CancellationToken.None,
            TimeSpan.FromSeconds(10), clock);
        await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Task pending = throttle.RequestAsync();
        await clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await throttle.DisposeAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        await Assert.ThrowsAsync<OperationCanceledException>(() => throttle.RequestAsync());
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, Volatile.Read(ref publishCount));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ShutdownDuringCallbackCancelsEveryReentrantWaiter(bool stop)
    {
        for (int mask = 0; mask < 8; mask++)
        {
            ManualTestClock clock = new();
            using CancellationTokenSource lifetime = new();
            int calls = 0;
            List<Task> reentrant = [];
            SnapshotPublishThrottle? publisher = null;
            await using SnapshotPublishThrottle throttle = new(() =>
            {
                if (Interlocked.Increment(ref calls) != 1) { return; }
                for (int i = 0; i < 3; i++)
                {
                    if ((mask & (1 << i)) == 0) { publisher!.Queue(); }
                    else { reentrant.Add(publisher!.RequestAsync()); }
                }
                reentrant.Add(publisher!.RequestAsync());
                clock.Advance(TimeSpan.FromSeconds(1));
                if (stop) { lifetime.Cancel(); }
            }, lifetime.Token, TimeSpan.FromSeconds(1), clock);
            publisher = throttle;
            await throttle.RequestAsync().WaitAsync(TimeSpan.FromSeconds(3));
            foreach (Task waiter in reentrant)
            {
                if (stop) { await Assert.ThrowsAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(3))); }
                else { await waiter.WaitAsync(TimeSpan.FromSeconds(3)); }
            }
            Assert.AreEqual(stop ? 1 : 2, Volatile.Read(ref calls), $"mask={mask}");
        }
    }
}
