namespace ClashTray.Core.Tests;

// One-shot timer scheduler for Task.Delay. Advancing time fires due timers
// synchronously; the tests await completion signals rather than real sleeps.
internal sealed class ManualTestClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private long _timestamp;
    private DateTimeOffset _utc = new(2026, 11, 4, 0, 0, 0, TimeSpan.Zero);
    public TaskCompletionSource<TimeSpan> DelayScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool HasPendingTimers { get { lock (_gate) { return _timers.Any(timer => timer.IsPending); } } }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() { lock (_gate) { return _timestamp; } }
    public override DateTimeOffset GetUtcNow() { lock (_gate) { return _utc; } }
    public void MoveWallClock(TimeSpan change) { lock (_gate) { _utc += change; } }

    public void Advance(TimeSpan elapsed)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _timestamp += elapsed.Ticks;
            _utc += elapsed;
            due = _timers.Where(timer => timer.TakeDue(_timestamp)).ToList();
        }
        foreach (ManualTimer timer in due) { timer.Fire(); }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Assert.AreEqual(Timeout.InfiniteTimeSpan, period);
        ManualTimer timer = new(this, callback, state);
        timer.Change(dueTime, period);
        lock (_gate) { _timers.Add(timer); }
        DelayScheduled.TrySetResult(dueTime);
        return timer;
    }

    private sealed class ManualTimer(ManualTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        private bool _disposed;
        private long? _due;
        public bool IsPending => _due.HasValue;
        public bool TakeDue(long now)
        {
            if (_disposed || _due is not long due || due > now) { return false; }
            _due = null;
            return true;
        }
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._gate)
            {
                if (_disposed) { return false; }
                _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._timestamp + dueTime.Ticks;
                return true;
            }
        }
        public void Dispose() { lock (clock._gate) { _disposed = true; _due = null; clock._timers.Remove(this); } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
