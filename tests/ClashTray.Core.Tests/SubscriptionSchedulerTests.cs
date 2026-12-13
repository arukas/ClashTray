using System.Threading.Channels;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SubscriptionSchedulerTests
{
    [TestMethod]
    public async Task AnExtremeFutureDateDoesNotBlockSiblingsOrExceedTheTimerBudget()
    {
        ManualTestClock clock = new();
        ConfigurationProfile future = new("future", "test", "a.yml", new Uri("https://example.test"), DateTimeOffset.MaxValue, false);
        ConfigurationProfile due = future with { Id = "due", LastRefreshed = null };
        List<string> refreshed = [];
        TaskCompletionSource<TimeSpan> waited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SubscriptionScheduler scheduler = new(_ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([future, due]),
            (profile, _) => { refreshed.Add(profile.Id); return Task.FromResult(true); },
            () => new(SubscriptionRefreshHours: 12), null, exception => waited.TrySetException(exception),
            (delay, token) => { waited.TrySetResult(delay); return Task.Delay(Timeout.InfiniteTimeSpan, token); }, clock);
        scheduler.Start();
        Assert.AreEqual(TimeSpan.FromHours(12), await waited.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual("due", refreshed.Single());
    }

    [TestMethod]
    public async Task EveryPersistableRefreshTimestampProducesARepresentableDeadline()
    {
        ManualTestClock clock = new();
        DateTimeOffset now = clock.GetUtcNow();
        ConfigurationProfile profile = new("id", "test", "test.yml", new Uri("https://example.test"), null, false);
        await using SubscriptionScheduler scheduler = new(_ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([]),
            (_, _) => Task.FromResult(true), () => new(), null, null, BlockingDelay, clock);
        foreach (DateTimeOffset last in new[] { DateTimeOffset.MinValue, now, DateTimeOffset.MaxValue.AddDays(-1), DateTimeOffset.MaxValue })
        {
            foreach (int hours in new[] { -1, 1, 24, 168, int.MaxValue })
            {
                TimeSpan interval = TimeSpan.FromHours(Math.Clamp(hours, 1, 168));
                SubscriptionScheduleInfo schedule = scheduler.Describe([profile with { LastRefreshed = last }],
                    new AppSettings(SubscriptionRefreshHours: hours)).Single();
                long expectedTicks = Math.Min(DateTimeOffset.MaxValue.Ticks, last.UtcTicks + interval.Ticks);
                Assert.AreEqual(expectedTicks, schedule.NextRefreshAt?.UtcTicks);
                Assert.AreEqual(last, schedule.LastSuccessAt);
            }
        }
    }

    [TestMethod]
    public async Task StartupCatchesUpOverdueAndLegacySubscriptions()
    {
        ManualTestClock clock = new();
        DateTimeOffset? lastRefreshed = null;
        int refreshCount = 0;
        TaskCompletionSource<bool> refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConfigurationProfile Profile() => new(
            "subscription",
            "测试订阅",
            Path.Combine(Path.GetTempPath(), "subscription.yaml"),
            new Uri("https://example.com/subscription.yaml"),
            lastRefreshed,
            false);

        await using SubscriptionScheduler scheduler = new(
            _ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Profile()]),
            (_, _) =>
            {
                refreshCount++;
                lastRefreshed = clock.GetUtcNow();
                refreshed.TrySetResult(true);
                return Task.FromResult(true);
            },
            () => new AppSettings(SubscriptionRefreshHours: 24),
            null,
            null,
            BlockingDelay,
            clock);

        scheduler.Start();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, refreshCount);
        Assert.AreEqual(clock.GetUtcNow(), lastRefreshed);
    }

    [TestMethod]
    public async Task CustomIntervalsOnlyRefreshDueProfilesAndOthersFollowGlobalSettings()
    {
        ManualTestClock clock = new();
        DateTimeOffset last = clock.GetUtcNow().AddHours(-2);
        ConfigurationProfile shared = new("shared", "shared", "a.yaml", new Uri("https://example.test/"), last, false);
        ConfigurationProfile[] profiles = [shared, shared with { Id = "short", RefreshHours = 1 }, shared with { Id = "long", RefreshHours = 168 }];
        List<string> refreshed = [];
        TaskCompletionSource<TimeSpan> waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SubscriptionScheduler scheduler = new(_ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>(profiles),
            (profile, _) => { refreshed.Add(profile.Id); return Task.FromResult(true); },
            () => new(SubscriptionRefreshHours: 24), null, exception => waiting.TrySetException(exception),
            (delay, token) => { waiting.TrySetResult(delay); return Task.Delay(Timeout.InfiniteTimeSpan, token); }, clock);
        scheduler.Start();
        Assert.AreEqual(TimeSpan.FromHours(1), await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.AreEqual("short", refreshed.Single());
        IReadOnlyList<SubscriptionScheduleInfo> schedules = scheduler.Describe(profiles, new(SubscriptionRefreshHours: 12));
        Assert.AreEqual(last.AddHours(12), schedules[0].NextRefreshAt);
        Assert.AreEqual(clock.GetUtcNow().AddHours(1), schedules[1].NextRefreshAt);
        Assert.AreEqual(last.AddHours(168), schedules[2].NextRefreshAt);
    }

    [TestMethod]
    public async Task ShorteningIntervalRecomputesAndRefreshesDueSubscription()
    {
        ManualTestClock clock = new();
        DateTimeOffset? lastRefreshed = clock.GetUtcNow().AddHours(-2);
        AppSettings settings = new(SubscriptionRefreshHours: 24);
        TaskCompletionSource<bool> delayEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> refreshed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshCount = 0;
        ConfigurationProfile Profile() => new(
            "subscription",
            "测试订阅",
            Path.Combine(Path.GetTempPath(), "subscription.yaml"),
            new Uri("https://example.com/subscription.yaml"),
            lastRefreshed,
            false);

        await using SubscriptionScheduler scheduler = new(
            _ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Profile()]),
            (_, _) =>
            {
                Interlocked.Increment(ref refreshCount);
                lastRefreshed = clock.GetUtcNow();
                refreshed.TrySetResult(true);
                return Task.FromResult(true);
            },
            () => settings,
            null,
            null,
            (_, cancellationToken) =>
            {
                delayEntered.TrySetResult(true);
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            clock);

        scheduler.Start();
        await delayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, refreshCount);

        settings = settings with { SubscriptionRefreshHours = 1 };
        scheduler.NotifyScheduleChanged();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, refreshCount);
    }

    [TestMethod]
    public async Task FailedRefreshRetriesWithBoundedBackoff()
    {
        ManualTestClock clock = new();
        DateTimeOffset? lastRefreshed = null;
        AppSettings settings = new(SubscriptionRefreshHours: 24);
        TaskCompletionSource<Exception> firstFailure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> retryScheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> secondRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshCount = 0;
        ConfigurationProfile Profile() => new(
            "subscription",
            "测试订阅",
            Path.Combine(Path.GetTempPath(), "subscription.yaml"),
            new Uri("https://example.com/subscription.yaml"),
            lastRefreshed,
            false);

        await using SubscriptionScheduler scheduler = new(
            _ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Profile()]),
            (_, _) =>
            {
                int attempt = Interlocked.Increment(ref refreshCount);
                if (attempt == 1)
                {
                    throw new HttpRequestException("订阅不可用");
                }

                lastRefreshed = clock.GetUtcNow();
                secondRefresh.TrySetResult(true);
                return Task.FromResult(true);
            },
            () => settings,
            (_, exception) => firstFailure.TrySetResult(exception),
            null,
            (delay, cancellationToken) =>
            {
                if (refreshCount == 1)
                {
                    Assert.AreEqual(TimeSpan.FromMinutes(1), delay);
                    retryScheduled.TrySetResult(true);
                }

                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
            clock);

        scheduler.Start();
        Exception failure = await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("订阅不可用", failure.Message);
        await retryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Rendering an older snapshot with no subscriptions must not erase the retry.
        Assert.IsEmpty(scheduler.Describe([], settings));
        SubscriptionScheduleInfo beforeRetry = scheduler.Describe([Profile()], settings).Single();
        Assert.AreEqual("订阅不可用", beforeRetry.LastFailureReason);
        Assert.AreEqual(clock.GetUtcNow().AddMinutes(1), beforeRetry.NextRefreshAt);

        clock.Advance(TimeSpan.FromMinutes(1));
        scheduler.NotifyScheduleChanged();
        await secondRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(2, refreshCount);
        SubscriptionScheduleInfo afterSuccess = scheduler.Describe([Profile()], settings).Single();
        Assert.IsNull(afterSuccess.LastFailureReason);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    [DataRow(6, true)]
    [DataRow(8, false)]
    public async Task PersistedManualSuccessResetsOnlyThatSubscriptionsFailureStreak(int failures, bool reverse)
    {
        await using SchedulerCycles cycles = new();
        ConfigurationProfile manual = Subscription("manual");
        ConfigurationProfile sibling = Subscription("sibling");
        ConfigurationProfile[] profiles = reverse ? [sibling, manual] : [manual, sibling];
        int[] minutes = [1, 2, 4, 8, 16, 30];
        for (int attempt = 0; attempt < failures; attempt++)
        {
            await cycles.RunAsync(profiles);
            TimeSpan delay = TimeSpan.FromMinutes(minutes[Math.Min(attempt, minutes.Length - 1)]);
            foreach (SubscriptionScheduleInfo schedule in cycles.Describe(profiles))
            {
                Assert.AreEqual(cycles.Clock.GetUtcNow() + delay, schedule.NextRefreshAt);
                Assert.AreEqual(schedule.ProfileId, schedule.LastFailureReason);
            }
            cycles.Clock.Advance(delay);
        }

        manual = manual with { LastRefreshed = cycles.Clock.GetUtcNow() };
        profiles = reverse ? [sibling, manual] : [manual, sibling];
        await cycles.RunAsync(profiles);
        Assert.IsNull(cycles.Describe(profiles).Single(row => row.ProfileId == manual.Id).LastFailureReason);
        Assert.AreEqual(failures, cycles.Attempts.Count(id => id == manual.Id));
        cycles.Clock.Advance(TimeSpan.FromHours(1));
        await cycles.RunAsync(profiles);
        SubscriptionScheduleInfo[] result = cycles.Describe(profiles).OrderBy(row => row.ProfileId).ToArray();
        Assert.AreEqual(cycles.Clock.GetUtcNow().AddMinutes(1), result[0].NextRefreshAt,
            "The first failure after a manual success must start a fresh retry sequence.");
        Assert.AreEqual(cycles.Clock.GetUtcNow().AddMinutes(minutes[Math.Min(failures + 1, minutes.Length - 1)]), result[1].NextRefreshAt);
        Assert.AreEqual(failures + 1, cycles.Attempts.Count(id => id == manual.Id));
        Assert.AreEqual(failures + 2, cycles.Attempts.Count(id => id == sibling.Id));
    }

    [TestMethod]
    [DataRow(-6, false)]
    [DataRow(-6, true)]
    [DataRow(0, true)]
    [DataRow(6, false)]
    [DataRow(6, true)]
    public async Task FailedSubscriptionRetriesAfterTheElapsedMinuteAcrossClockChanges(int hours, bool persisted)
    {
        await using SchedulerCycles cycles = new();
        DateTimeOffset started = cycles.Clock.GetUtcNow();
        ConfigurationProfile profile = Subscription("test") with { LastRefreshed = persisted ? started.AddHours(-2) : null };
        await cycles.RunAsync(profile);
        cycles.Clock.MoveWallClock(TimeSpan.FromHours(hours));
        cycles.Clock.Advance(TimeSpan.FromSeconds(59));
        await cycles.RunAsync(profile);
        Assert.AreEqual(1, cycles.Attempts.Count, "Retry ran before one elapsed minute.");
        SubscriptionScheduleInfo waiting = cycles.Describe(profile).Single();
        Assert.AreEqual(started, waiting.LastFailureAt);
        Assert.AreEqual(cycles.Clock.GetUtcNow().AddSeconds(1), waiting.NextRefreshAt);
        cycles.Clock.Advance(TimeSpan.FromSeconds(1));
        await cycles.RunAsync(profile);
        Assert.AreEqual(2, cycles.Attempts.Count);
        Assert.AreEqual(cycles.Clock.GetUtcNow().AddMinutes(2), cycles.Describe(profile).Single().NextRefreshAt);
    }

    [TestMethod]
    [DataRow(-6)]
    [DataRow(6)]
    public async Task ClockCorrectionDuringTheFirstDownloadCannotChangeEitherProfilesRetry(int hours)
    {
        await using SchedulerCycles cycles = new();
        DateTimeOffset previousSuccess = cycles.Clock.GetUtcNow().AddHours(-2);
        ConfigurationProfile a = Subscription("first") with { LastRefreshed = previousSuccess };
        ConfigurationProfile b = Subscription("second") with { LastRefreshed = previousSuccess };
        cycles.Succeeds = profile =>
        {
            if (profile.Id == a.Id) { cycles.Clock.MoveWallClock(TimeSpan.FromHours(hours)); }
            return false;
        };
        await cycles.RunAsync(a, b);
        foreach (SubscriptionScheduleInfo row in cycles.Describe(a, b))
        {
            Assert.AreEqual(cycles.Clock.GetUtcNow().AddMinutes(1), row.NextRefreshAt, row.ProfileId);
        }
    }

    [TestMethod]
    [DataRow(-6, 1)]
    [DataRow(0, 4)]
    [DataRow(6, 4)]
    public async Task ChangingTheConfiguredIntervalDuringRetryHonorsTheRemainingTime(int shiftHours, int interval)
    {
        await using SchedulerCycles cycles = new();
        ConfigurationProfile profile = Subscription("test") with { LastRefreshed = cycles.Clock.GetUtcNow().AddHours(-2) };
        await cycles.RunAsync(profile);
        cycles.Clock.MoveWallClock(TimeSpan.FromHours(shiftHours));
        cycles.SetRefreshHours(interval);
        TimeSpan expected = interval == 1 ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(2);
        Assert.AreEqual(cycles.Clock.GetUtcNow() + expected, cycles.Describe(profile).Single().NextRefreshAt);
        cycles.Clock.Advance(expected - TimeSpan.FromSeconds(1));
        await cycles.RunAsync(profile);
        Assert.AreEqual(1, cycles.Attempts.Count);
        cycles.Clock.Advance(TimeSpan.FromSeconds(1));
        await cycles.RunAsync(profile);
        Assert.AreEqual(2, cycles.Attempts.Count);
    }

    [TestMethod]
    public async Task ANewPersistedSuccessOverridesAnEarlierScheduledCompletionAfterAClockCorrection()
    {
        await using SchedulerCycles cycles = new();
        cycles.Succeeds = _ => true;
        ConfigurationProfile profile = Subscription("test");
        await cycles.RunAsync(profile);
        cycles.Clock.MoveWallClock(TimeSpan.FromHours(-6));
        profile = profile with { LastRefreshed = cycles.Clock.GetUtcNow() };
        await cycles.RunAsync(profile);
        Assert.AreEqual(cycles.Clock.GetUtcNow().AddHours(1), cycles.Describe(profile).Single().NextRefreshAt);
        cycles.Clock.Advance(TimeSpan.FromHours(1));
        await cycles.RunAsync(profile);
        Assert.AreEqual(2, cycles.Attempts.Count);
    }

    [TestMethod]
    [DataRow(-12)]
    [DataRow(0)]
    [DataRow(12)]
    public async Task RetryTimerFiresWithoutAnotherCatalogNotification(int shiftHours)
    {
        ManualTestClock clock = new();
        TaskCompletionSource retried = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        await using SubscriptionScheduler scheduler = new(
            _ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Subscription("timer")]),
            (_, _) =>
            {
                if (Interlocked.Increment(ref attempts) == 1) { throw new IOException("retry"); }
                retried.TrySetResult();
                return Task.FromResult(true);
            }, () => new(), null, null, delay: null, timeProvider: clock);
        scheduler.Start();
        Assert.AreEqual(TimeSpan.FromMinutes(1), await clock.DelayScheduled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        clock.MoveWallClock(TimeSpan.FromHours(shiftHours));
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.AreEqual(1, Volatile.Read(ref attempts));
        clock.Advance(TimeSpan.FromSeconds(1));
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(2, Volatile.Read(ref attempts));
    }

    [TestMethod]
    public async Task CatalogChangesCanWakeTheSchedulerDuringCycleFailureRecovery()
    {
        int calls = 0;
        TaskCompletionSource<TimeSpan> waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource recovered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SubscriptionScheduler scheduler = new(
            _ => Interlocked.Increment(ref calls) == 1 ? throw new IOException("catalog") :
                Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Subscription("recovered")]),
            (_, _) => { recovered.TrySetResult(); return Task.CompletedTask; }, () => new(),
            delay: (delay, token) => { waiting.TrySetResult(delay); return BlockingDelay(delay, token); });
        scheduler.Start();
        Assert.AreEqual(TimeSpan.FromMinutes(5), await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        scheduler.NotifyScheduleChanged();
        await recovered.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public async Task AllShutdownCallersWaitForTheInFlightRefreshToFinish()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SubscriptionScheduler scheduler = new(
            _ => Task.FromResult<IReadOnlyList<ConfigurationProfile>>([Subscription("active")]),
            async (_, token) =>
            {
                entered.TrySetResult();
                try { await BlockingDelay(TimeSpan.Zero, token); }
                finally
                {
                    canceled.TrySetResult();
                    await release.Task;
                }
            }, () => new());
        scheduler.Start();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Task first = scheduler.DisposeAsync().AsTask();
        try
        {
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task second = scheduler.DisposeAsync().AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);
            Assert.ThrowsExactly<ObjectDisposedException>(scheduler.Start);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [TestMethod]
    public async Task OnlyAuthoritativeCatalogRemovalCanForgetSubscriptionAttempts()
    {
        ConfigurationProfile[] profiles = [Subscription("first"), Subscription("second"), Subscription("third")];
        for (int success = 0; success < 8; success++)
        {
            for (int retained = 0; retained < 8; retained++)
            {
                await using SchedulerCycles cycles = new();
                cycles.Succeeds = profile => (success & (1 << Array.IndexOf(profiles, profile))) != 0;
                await cycles.RunAsync(profiles);
                Assert.HasCount(3, cycles.Attempts);
                ConfigurationProfile[] subset = profiles.Where((_, i) => (retained & (1 << i)) != 0).ToArray();
                SubscriptionScheduleInfo[] before = cycles.Describe(profiles).ToArray();
                Assert.HasCount(subset.Length, cycles.Describe(subset));
                CollectionAssert.AreEqual(before, cycles.Describe(profiles).ToArray());

                await cycles.RunAsync(subset);
                Assert.HasCount(3, cycles.Attempts);
                cycles.Attempts.Clear();
                await cycles.RunAsync(profiles);
                string[] removed = profiles.Except(subset).Select(profile => profile.Id).ToArray();
                CollectionAssert.AreEquivalent(removed, cycles.Attempts);
            }
        }
    }

    private static ConfigurationProfile Subscription(string id) =>
        new(id, id, "test.yml", new Uri("https://example.test"), null, false);

    // Hold each catalog read until the test supplies the next authoritative profile snapshot.
    private sealed class SchedulerCycles : IAsyncDisposable
    {
        private readonly Channel<TaskCompletionSource<IReadOnlyList<ConfigurationProfile>>> _reads =
            Channel.CreateUnbounded<TaskCompletionSource<IReadOnlyList<ConfigurationProfile>>>();
        private readonly SubscriptionScheduler _scheduler;
        private AppSettings _settings = new(SubscriptionRefreshHours: 1);
        public ManualTestClock Clock { get; } = new();
        public List<string> Attempts { get; } = [];
        public Func<ConfigurationProfile, bool>? Succeeds { get; set; }
        public void SetRefreshHours(int hours) => _settings = _settings with { SubscriptionRefreshHours = hours };

        public SchedulerCycles()
        {
            _scheduler = new(ReadAsync, (profile, _) =>
                {
                    Attempts.Add(profile.Id);
                    if (Succeeds?.Invoke(profile) == true) { return Task.FromResult(true); }
                    throw new IOException(profile.Id);
                }, () => _settings, null, null, BlockingDelay, Clock);
            _scheduler.Start();
        }

        public IReadOnlyList<SubscriptionScheduleInfo> Describe(params ConfigurationProfile[] profiles) =>
            _scheduler.Describe(profiles, _settings);

        public async Task RunAsync(params ConfigurationProfile[] profiles)
        {
            TaskCompletionSource<IReadOnlyList<ConfigurationProfile>> read =
                await _reads.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            _scheduler.NotifyScheduleChanged();
            read.SetResult(profiles);
            await _reads.Reader.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }

        private async Task<IReadOnlyList<ConfigurationProfile>> ReadAsync(CancellationToken token)
        {
            TaskCompletionSource<IReadOnlyList<ConfigurationProfile>> read = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await _reads.Writer.WriteAsync(read, token);
            return await read.Task.WaitAsync(token);
        }

        public ValueTask DisposeAsync() => _scheduler.DisposeAsync();
    }

    private static Task BlockingDelay(TimeSpan _, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
}
