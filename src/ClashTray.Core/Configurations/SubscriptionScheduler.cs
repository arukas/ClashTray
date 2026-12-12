using ClashTray.Contracts;
using System.Diagnostics.CodeAnalysis;

namespace ClashTray.Core;

/// <summary>
/// Schedules subscription refreshes per profile. A profile is due when the
/// persisted <see cref="ConfigurationProfile.LastRefreshed"/> plus its own
/// interval or the global default has elapsed. Profiles without a timestamp are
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
    private readonly TimeProvider _clock;
    private readonly object _stateGate = new();
    private readonly Dictionary<string, SubscriptionFailure> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SuccessfulAttempt> _lastSuccessfulAttempts = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource _scheduleChanged = CreateSignal();
    private readonly CancellationTokenSource _cts = new();
    private Task? _task;
    private Task? _shutdown;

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
            timeProvider: null)
    {
    }

    internal SubscriptionScheduler(
        Func<CancellationToken, Task<IReadOnlyList<ConfigurationProfile>>> listProfiles,
        Func<ConfigurationProfile, CancellationToken, Task<bool>> refreshProfile,
        Func<AppSettings> settings,
        Action<ConfigurationProfile, Exception>? onRefreshFailed,
        Action<Exception>? onCycleFailed,
        Func<TimeSpan, CancellationToken, Task>? delay,
        TimeProvider? timeProvider)
    {
        _listProfiles = listProfiles ?? throw new ArgumentNullException(nameof(listProfiles));
        _refreshProfile = refreshProfile ?? throw new ArgumentNullException(nameof(refreshProfile));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onRefreshFailed = onRefreshFailed;
        _onCycleFailed = onCycleFailed;
        _clock = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _clock, token));
    }

    public void Start()
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_shutdown is not null, this);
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
            if (_shutdown is not null)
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
        return DescribeCore(profiles, settings, ObserveTime());
    }

    public ValueTask DisposeAsync()
    {
        lock (_stateGate)
        {
            return new ValueTask(_shutdown ??= StopAsync(_task));
        }
    }

    private async Task StopAsync(Task? task)
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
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
                ClockSample observation = ObserveTime();
                DateTimeOffset now = observation.Utc;
                AppSettings currentSettings = _settings();
                IReadOnlyList<SubscriptionScheduleInfo> schedules = DescribeCore(
                    subscriptions,
                    currentSettings,
                    observation);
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

                        await RefreshOneAsync(profile, observation, token).ConfigureAwait(false);
                    }

                    continue;
                }

                TimeSpan interval = GetRefreshInterval(currentSettings);
                TimeSpan nextDelay = schedules.Min(schedule => schedule.NextRefreshAt - now) ?? interval;
                // A persisted future date can be beyond the system timer's range.
                nextDelay = TimeSpan.FromTicks(Math.Clamp(nextDelay.Ticks, TimeSpan.TicksPerSecond, interval.Ticks));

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
                    await WaitForScheduleChangeAsync(TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A per-profile refresh failure is recorded and reported without terminating the scheduler loop.")]
    private async Task RefreshOneAsync(ConfigurationProfile profile, ClockSample observation, CancellationToken token)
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
                _lastSuccessfulAttempts[profile.Id] = new(profile.LastRefreshed, _clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            RecordFailure(profile, observation, exception);
        }
    }

    private void RecordFailure(ConfigurationProfile profile, ClockSample observation, Exception exception)
    {
        ClockSample failed = ObserveTime();
        lock (_stateGate)
        {
            SubscriptionFailure? previous = FailureFor(profile);
            // The whole batch was due at observation, even if UTC changed during another download.
            TimeSpan? successAge = previous?.SuccessAgeAtFailure is { } age
                ? age + _clock.GetElapsedTime(previous.FailedAt.Timestamp, failed.Timestamp)
                : observation.Utc - LastSuccessfulRefresh(profile) + _clock.GetElapsedTime(observation.Timestamp, failed.Timestamp);
            _failures[profile.Id] = new(
                Math.Min((previous?.ConsecutiveFailures ?? 0) + 1, RetryDelays.Length),
                profile.LastRefreshed, failed, successAge, ErrorSanitizer.Sanitize(exception));
        }

        NotifyRefreshFailed(profile, exception);
    }

    private List<SubscriptionScheduleInfo> DescribeCore(
        IReadOnlyList<ConfigurationProfile> profiles,
        AppSettings settings,
        ClockSample observation)
    {
        DateTimeOffset now = observation.Utc;
        List<SubscriptionScheduleInfo> result = [];
        lock (_stateGate)
        {
            foreach (ConfigurationProfile profile in profiles)
            {
                if (profile.SubscriptionUri is null)
                {
                    continue;
                }

                TimeSpan interval = GetRefreshInterval(settings, profile);
                DateTimeOffset? lastSuccess = LastSuccessfulRefresh(profile);
                SubscriptionFailure? failure = FailureFor(profile);
                DateTimeOffset nextRefresh;
                if (failure is null)
                {
                    nextRefresh = lastSuccess is { } success ? DueAfter(success, interval) : now;
                }
                else
                {
                    TimeSpan wait = RetryDelays[failure.ConsecutiveFailures - 1];
                    // An interval increase can postpone a retry. Both waits run from the same monotonic observation.
                    if (failure.SuccessAgeAtFailure is { } age && interval - age > wait) { wait = interval - age; }
                    TimeSpan remaining = wait - _clock.GetElapsedTime(failure.FailedAt.Timestamp, observation.Timestamp);
                    nextRefresh = remaining > TimeSpan.Zero ? DueAfter(now, remaining) : now;
                }

                result.Add(new SubscriptionScheduleInfo(
                    profile.Id,
                    profile.LastRefreshed,
                    nextRefresh,
                    failure?.Reason,
                    failure?.FailedAt.Utc));
            }
        }

        return result;
    }

    private SubscriptionFailure? FailureFor(ConfigurationProfile profile) =>
        _failures.TryGetValue(profile.Id, out SubscriptionFailure? failure)
        && failure.PersistedSuccess == profile.LastRefreshed ? failure : null;

    private DateTimeOffset? LastSuccessfulRefresh(ConfigurationProfile profile) =>
        _lastSuccessfulAttempts.TryGetValue(profile.Id, out SuccessfulAttempt? attempt)
        && attempt.PersistedSuccess == profile.LastRefreshed ? attempt.CompletedAt : profile.LastRefreshed;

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

    private static TimeSpan GetRefreshInterval(AppSettings settings, ConfigurationProfile? profile = null) =>
        TimeSpan.FromHours(Math.Clamp(profile?.RefreshHours ?? settings.SubscriptionRefreshHours, 1, 168));

    private static DateTimeOffset DueAfter(DateTimeOffset timestamp, TimeSpan interval) =>
        new(Math.Min(timestamp.UtcTicks + interval.Ticks, DateTimeOffset.MaxValue.Ticks), TimeSpan.Zero);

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

    private ClockSample ObserveTime() => new(_clock.GetUtcNow(), _clock.GetTimestamp());
    private readonly record struct ClockSample(DateTimeOffset Utc, long Timestamp);

    private sealed record SuccessfulAttempt(DateTimeOffset? PersistedSuccess, DateTimeOffset CompletedAt);

    private sealed record SubscriptionFailure(
        int ConsecutiveFailures,
        DateTimeOffset? PersistedSuccess,
        ClockSample FailedAt,
        TimeSpan? SuccessAgeAtFailure,
        string Reason);
}
