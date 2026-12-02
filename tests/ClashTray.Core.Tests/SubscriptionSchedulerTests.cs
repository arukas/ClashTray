using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SubscriptionSchedulerTests
{
    [TestMethod]
    public async Task StartupCatchesUpOverdueAndLegacySubscriptions()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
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
                lastRefreshed = clock.UtcNow;
                refreshed.TrySetResult(true);
                return Task.FromResult(true);
            },
            () => new AppSettings(SubscriptionRefreshHours: 24),
            null,
            null,
            BlockingDelay,
            () => clock.UtcNow);

        scheduler.Start();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, refreshCount);
        Assert.AreEqual(clock.UtcNow, lastRefreshed);
    }

    [TestMethod]
    public async Task ShorteningIntervalRecomputesAndRefreshesDueSubscription()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
        DateTimeOffset? lastRefreshed = clock.UtcNow.AddHours(-2);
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
                lastRefreshed = clock.UtcNow;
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
            () => clock.UtcNow);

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
        TestClock clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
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

                lastRefreshed = clock.UtcNow;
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
            () => clock.UtcNow);

        scheduler.Start();
        Exception failure = await firstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("订阅不可用", failure.Message);
        await retryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Rendering an older snapshot with no subscriptions must not erase the retry.
        Assert.IsEmpty(scheduler.Describe([], settings));
        SubscriptionScheduleInfo beforeRetry = scheduler.Describe([Profile()], settings).Single();
        Assert.AreEqual("订阅不可用", beforeRetry.LastFailureReason);
        Assert.AreEqual(clock.UtcNow.AddMinutes(1), beforeRetry.NextRefreshAt);

        clock.Advance(TimeSpan.FromMinutes(1));
        scheduler.NotifyScheduleChanged();
        await secondRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(2, refreshCount);
        SubscriptionScheduleInfo afterSuccess = scheduler.Describe([Profile()], settings).Single();
        Assert.IsNull(afterSuccess.LastFailureReason);
    }

    private static Task BlockingDelay(TimeSpan _, CancellationToken cancellationToken) =>
        Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

    private sealed class TestClock(DateTimeOffset utcNow)
    {
        private DateTimeOffset _utcNow = utcNow;

        public DateTimeOffset UtcNow => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }
}
