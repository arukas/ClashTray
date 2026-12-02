using ClashTray.Contracts;
using System.Diagnostics.CodeAnalysis;

namespace ClashTray.Core;

/// <summary>
/// Schedules subscription refreshes per profile. A profile is due when the
/// persisted <see cref="ConfigurationProfile.LastRefreshed"/> plus the current
/// user interval has elapsed; profiles without a timestamp (legacy data) are
/// immediately due. Failed refreshes retry with bounded exponential backoff.
/// </summary>
public sealed class SubscriptionScheduler : IAsyncDisposable
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(4),
        TimeSpan.FromMinutes(8),
        TimeSpan.FromMinutes(16),
        TimeSpan.FromMinutes(30)
    ];

    private readonly Func<CancellationToken, Task<IReadOnlyList<ConfigurationProfile>>> _listProfiles;
    private readonly Func<ConfigurationProfile, CancellationToken, Task<bool>> _refreshProfile;
    private readonly Func<AppSettings> _settings;
    private readonly Action<ConfigurationProfile, Exception>? _onRefreshFailed;
    private readonly Action<Exception>? _onCycleFailed;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _stateGate = new();
    private readonly Dictionary<string, SubscriptionFailure> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastSuccessfulAttempts = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource _scheduleChanged = CreateSignal();
    private readonly CancellationTokenSource _cts = new();
    private Task? _task;
    private int _disposed;

    public SubscriptionScheduler(
        Func<CancellationToken, Task<IReadOnlyList<ConfigurationProfile>>> listProfiles,
        Func<ConfigurationProfile, CancellationToken, Task> refreshProfile,
        Func<AppSettings> settings,
        Action<ConfigurationProfile, Exception>? onRefreshFailed = null,
        Action<Exception>? onCycleFailed = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        : this(
            listProfiles,
            AsAppliedRefresh(refreshProfile),
            settings,
            onRefreshFailed,
            onCycleFailed,
            delay,
            utcNow: null)
    {
    }

    internal SubscriptionScheduler(
        Func<CancellationToken, Task<IReadOnlyList<ConfigurationProfile>>> listProfiles,
        Func<ConfigurationProfile, CancellationToken, Task<bool>> refreshProfile,
        Func<AppSettings> settings,
        Action<ConfigurationProfile, Exception>? onRefreshFailed,
        Action<Exception>? onCycleFailed,
        Func<TimeSpan, CancellationToken, Task>? delay,
        Func<DateTimeOffset>? utcNow)
    {
        _listProfiles = listProfiles ?? throw new ArgumentNullException(nameof(listProfiles));
        _refreshProfile = refreshProfile ?? throw new ArgumentNullException(nameof(refreshProfile));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onRefreshFailed = onRefreshFailed;
        _onCycleFailed = onCycleFailed;
        _delay = delay ?? Task.Delay;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _task ??= Task.Run(RunAsync);
        }
    }

    /// <summary>
    /// Wakes the scheduler so settings and profile changes are reflected
    /// without waiting for the previously computed due time.
    /// </summary>
    public void NotifyScheduleChanged()
    {
        TaskCompletionSource signal;
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            signal = _scheduleChanged;
        }

        signal.TrySetResult();
    }

    /// <summary>
    /// Projects the current refresh schedule for the UI. The result is derived
    /// from persisted timestamps plus in-memory retry state; no network access
    /// or scheduling side effect happens here.
    /// </summary>
    public IReadOnlyList<SubscriptionScheduleInfo> Describe(
        IReadOnlyList<ConfigurationProfile> profiles,
        AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(settings);
        return DescribeCore(profiles, settings, _utcNow());
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _cts.CancelAsync();
        Task? task = _task;
        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The scheduler loop must keep running; per-profile and per-cycle failures are reported through the failure callbacks.")]
    private async Task RunAsync()
    {
        CancellationToken token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<ConfigurationProfile> profiles = await _listProfiles(token).ConfigureAwait(false);
                ConfigurationProfile[] subscriptions = profiles
                    .Where(profile => profile.SubscriptionUri is not null)
                    .ToArray();
                RemoveMissingProfiles(subscriptions);
                DateTimeOffset now = _utcNow();
                AppSettings currentSettings = _settings();
                IReadOnlyList<SubscriptionScheduleInfo> schedules = DescribeCore(
                    subscriptions,
                    currentSettings,
                    now);
                HashSet<string> dueIds = schedules
                    .Where(schedule => schedule.NextRefreshAt is not { } next || next <= now)
                    .Select(schedule => schedule.ProfileId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (dueIds.Count > 0)
                {
                    foreach (ConfigurationProfile profile in subscriptions)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!dueIds.Contains(profile.Id))
                        {
                            continue;
                        }

                        await RefreshOneAsync(profile, token).ConfigureAwait(false);
                    }

                    continue;
                }

                TimeSpan nextDelay = schedules
                    .Select(schedule => schedule.NextRefreshAt)
                    .OfType<DateTimeOffset>()
                    .DefaultIfEmpty(now + GetRefreshInterval(currentSettings))
                    .Min() - now;
                if (nextDelay < TimeSpan.FromSeconds(1))
                {
                    nextDelay = TimeSpan.FromSeconds(1);
                }

                await WaitForScheduleChangeAsync(nextDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                NotifyCycleFailed(exception);
                try
                {
                    await _delay(TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A per-profile refresh failure is recorded and reported without terminating the scheduler loop.")]
    private async Task RefreshOneAsync(ConfigurationProfile profile, CancellationToken token)
    {
        try
        {
            if (!await _refreshProfile(profile, token).ConfigureAwait(false))
            {
                return;
            }

            lock (_stateGate)
            {
                _failures.Remove(profile.Id);
                _lastSuccessfulAttempts[profile.Id] = _utcNow();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            RecordFailure(profile, exception);
        }
    }

    private void RecordFailure(ConfigurationProfile profile, Exception exception)
    {
        DateTimeOffset now = _utcNow();
        lock (_stateGate)
        {
            int consecutiveFailures = _failures.TryGetValue(profile.Id, out SubscriptionFailure? existing)
                ? existing.ConsecutiveFailures + 1
                : 1;
            _failures[profile.Id] = new SubscriptionFailure(
                consecutiveFailures,
                now,
                ErrorSanitizer.Sanitize(exception));
        }

        NotifyRefreshFailed(profile, exception);
        NotifyScheduleChanged();
    }

    private List<SubscriptionScheduleInfo> DescribeCore(
        IReadOnlyList<ConfigurationProfile> profiles,
        AppSettings settings,
        DateTimeOffset now)
    {
        TimeSpan interval = GetRefreshInterval(settings);
        List<SubscriptionScheduleInfo> result = [];
        lock (_stateGate)
        {
            foreach (ConfigurationProfile profile in profiles)
            {
                if (profile.SubscriptionUri is null)
                {
                    continue;
                }

                DateTimeOffset? lastSuccess = profile.LastRefreshed;
                if (_lastSuccessfulAttempts.TryGetValue(profile.Id, out DateTimeOffset completedAt)
                    && (lastSuccess is null || completedAt > lastSuccess.Value))
                {
                    lastSuccess = completedAt;
                }

                SubscriptionFailure? failure = _failures.GetValueOrDefault(profile.Id);
                if (failure is not null
                    && profile.LastRefreshed is { } persistedSuccess
                    && persistedSuccess >= failure.LastFailureAt)
                {
                    failure = null;
                }

                DateTimeOffset nextRefresh = lastSuccess is { } success
                    ? success + interval
                    : now;
                if (failure is not null)
                {
                    DateTimeOffset retryAt = failure.LastFailureAt + GetRetryDelay(failure.ConsecutiveFailures);
                    if (retryAt > nextRefresh)
                    {
                        nextRefresh = retryAt;
                    }
                }

                result.Add(new SubscriptionScheduleInfo(
                    profile.Id,
                    profile.LastRefreshed,
                    nextRefresh,
                    failure?.Reason,
                    failure?.LastFailureAt));
            }
        }

        return result;
    }

    private void RemoveMissingProfiles(IReadOnlyList<ConfigurationProfile> subscriptions)
    {
        HashSet<string> liveIds = subscriptions.Select(profile => profile.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_stateGate)
        {
            foreach (string staleId in _failures.Keys.Where(id => !liveIds.Contains(id)).ToArray())
            {
                _failures.Remove(staleId);
            }

            foreach (string staleId in _lastSuccessfulAttempts.Keys.Where(id => !liveIds.Contains(id)).ToArray())
            {
                _lastSuccessfulAttempts.Remove(staleId);
            }
        }
    }

    private static Func<ConfigurationProfile, CancellationToken, Task<bool>> AsAppliedRefresh(
        Func<ConfigurationProfile, CancellationToken, Task> refreshProfile)
    {
        ArgumentNullException.ThrowIfNull(refreshProfile);
        return async (profile, token) =>
        {
            await refreshProfile(profile, token).ConfigureAwait(false);
            return true;
        };
    }

    private async Task WaitForScheduleChangeAsync(TimeSpan delay, CancellationToken token)
    {
        TaskCompletionSource signalSource;
        lock (_stateGate)
        {
            signalSource = _scheduleChanged;
        }

        using CancellationTokenSource waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task delayTask = _delay(delay, waitCancellation.Token);
        Task completed = await Task.WhenAny(signalSource.Task, delayTask).ConfigureAwait(false);
        if (completed == signalSource.Task)
        {
            // Keep a completed signal latched until this waiter consumes it, so
            // a notification raised while the loop was computing the next due
            // time cannot be lost between the check and the wait.
            lock (_stateGate)
            {
                if (ReferenceEquals(_scheduleChanged, signalSource))
                {
                    _scheduleChanged = CreateSignal();
                }
            }

            await waitCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await delayTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested && !token.IsCancellationRequested)
            {
            }

            return;
        }

        await delayTask.ConfigureAwait(false);
    }

    private static TimeSpan GetRefreshInterval(AppSettings settings) =>
        TimeSpan.FromHours(Math.Clamp(settings.SubscriptionRefreshHours, 1, 168));

    private static TimeSpan GetRetryDelay(int consecutiveFailures)
    {
        int index = Math.Clamp(consecutiveFailures - 1, 0, RetryDelays.Length - 1);
        TimeSpan interval = RetryDelays[index];
        return interval;
    }

    private static TaskCompletionSource CreateSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A throwing notification callback must not terminate the scheduler loop.")]
    private void NotifyRefreshFailed(ConfigurationProfile profile, Exception exception)
    {
        try
        {
            _onRefreshFailed?.Invoke(profile, exception);
        }
        catch
        {
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A throwing notification callback must not terminate the scheduler loop.")]
    private void NotifyCycleFailed(Exception exception)
    {
        try
        {
            _onCycleFailed?.Invoke(exception);
        }
        catch
        {
        }
    }

    private sealed record SubscriptionFailure(
        int ConsecutiveFailures,
        DateTimeOffset LastFailureAt,
        string Reason);
}
