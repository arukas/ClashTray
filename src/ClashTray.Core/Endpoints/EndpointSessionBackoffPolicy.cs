namespace ClashTray.Core;

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Security",
    "CA5394:Do not use insecure randomness",
    Justification = "Backoff jitter is scheduling noise and is never used for security or identity.")]
public sealed class EndpointSessionBackoffPolicy
{
    private const long MaximumDelayTicks = 30 * TimeSpan.TicksPerSecond;
    private static readonly TimeSpan[] DefaultDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    private readonly TimeSpan[] _delays;
    private readonly object _randomGate = new();
    private readonly TimeSpan _maxJitter;
    private readonly Random _random;

    public EndpointSessionBackoffPolicy(
        IReadOnlyList<TimeSpan>? delays = null,
        TimeSpan? maxJitter = null,
        Random? random = null)
    {
        _delays = (delays ?? DefaultDelays).ToArray();
        if (_delays.Length == 0 || _delays.Any(delay => delay <= TimeSpan.Zero))
        {
            throw new ArgumentException("Backoff delays must contain only positive values.", nameof(delays));
        }

        _maxJitter = maxJitter ?? TimeSpan.FromMilliseconds(250);
        if (_maxJitter < TimeSpan.Zero || _maxJitter > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(maxJitter));
        }

        _random = random ?? Random.Shared;
    }

    public TimeSpan GetDelay(int retryAttempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retryAttempt);

        long baseTicks = _delays[Math.Min(retryAttempt - 1, _delays.Length - 1)].Ticks;
        if (_maxJitter == TimeSpan.Zero)
        {
            return TimeSpan.FromTicks(Math.Min(baseTicks, MaximumDelayTicks));
        }

        double randomFactor;
        lock (_randomGate)
        {
            randomFactor = (_random.NextDouble() * 2) - 1;
        }

        long jitterTicks = (long)(_maxJitter.Ticks * randomFactor);
        // A larger base always saturates, even at the most negative jitter.
        long boundedBase = Math.Min(baseTicks, MaximumDelayTicks + _maxJitter.Ticks);
        return TimeSpan.FromTicks(Math.Clamp(boundedBase + jitterTicks, TimeSpan.TicksPerMillisecond, MaximumDelayTicks));
    }
}
