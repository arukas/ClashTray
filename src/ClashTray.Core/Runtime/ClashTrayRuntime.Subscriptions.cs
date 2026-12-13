using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    public Task<ConfigurationProfile> ImportSubscriptionAsync(Uri uri, string? name = null, CancellationToken cancellationToken = default) =>
        RunSubscriptionAsync(token => ImportSubscriptionCoreAsync(uri, name, token), cancellationToken);

    private async Task<ConfigurationProfile> ImportSubscriptionCoreAsync(Uri uri, string? name, CancellationToken token)
    {
        UpdateSubscriptionState(SubscriptionState.Downloading, null);
        SubscriptionDownload download = await _configurationStore.DownloadSubscriptionAsync(uri, name, cancellationToken: token);
        using OperationGate.Lease lease = await _operationLock.AcquireAsync(token);
        await RecoverPendingSettingsAsync(token);
        if (string.Equals(download.ProfileId, _settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase)
            && await _configurationStore.FindAsync(download.ProfileId, token) is ConfigurationProfile current)
        {
            // A repeated import can change the active YAML without changing its ID.
            // Use the refresh transaction so a failed apply restores its previous contents.
            ConfigurationProfile refreshed = await _subscriptionRefresh.CommitCoreLockedAsync(
                current with { Name = download.Name }, download, lease, token);
            SetManualConfigurationOverride(refreshed.Id);
            return refreshed;
        }

        ConfigurationImportResult imported = await _configurationStore.CommitSubscriptionDownloadAsync(
            download, currentProfile: null, token);
        await SetActiveConfigurationCoreAsync(imported.Profile.Id, lease, token);
        UpdateSubscriptionState(SubscriptionState.Succeeded, null);
        return imported.Profile;
    }

    public Task RefreshSubscriptionAsync(ConfigurationProfile profile, CancellationToken cancellationToken = default) =>
        RefreshSubscriptionCoreAsync(profile, scheduled: false, edit: null, cancellationToken);

    public async Task UpdateSubscriptionAsync(ConfigurationProfile profile, string name, Uri uri, int? refreshHours,
        CancellationToken cancellationToken = default)
    {
        ConfigurationProfile edit = ConfigurationStore.WithSubscriptionChanges(profile, name, uri, refreshHours);
        if (!await RefreshSubscriptionCoreAsync(profile, scheduled: false, edit, cancellationToken))
        {
            throw new InvalidOperationException("订阅已删除或被修改，请重新选择后再编辑。");
        }
    }

    private async Task<bool> RefreshSubscriptionCoreAsync(
        ConfigurationProfile profile,
        bool scheduled,
        ConfigurationProfile? edit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return await RunSubscriptionAsync(token => RefreshCurrentSubscriptionAsync(profile, scheduled, edit, token), cancellationToken);
    }

    private async Task<bool> RefreshCurrentSubscriptionAsync(
        ConfigurationProfile profile,
        bool scheduled,
        ConfigurationProfile? edit,
        CancellationToken token)
    {
        ConfigurationProfile? current = await _configurationStore.FindAsync(profile.Id, token);
        if (current?.SubscriptionUri is null
            || (scheduled && (current.LastRefreshed != profile.LastRefreshed || current.RefreshHours != profile.RefreshHours))
            || (edit is not null && (current.SubscriptionUri.AbsoluteUri != profile.SubscriptionUri?.AbsoluteUri
                || current.Name != profile.Name || current.RefreshHours != profile.RefreshHours)))
        {
            return false;
        }

        SubscriptionDownload? download = null;
        if (edit is null || edit.SubscriptionUri?.AbsoluteUri != current.SubscriptionUri.AbsoluteUri)
        {
            UpdateSubscriptionState(SubscriptionState.Downloading, null);
            download = await _configurationStore.DownloadSubscriptionAsync(
                edit?.SubscriptionUri ?? current.SubscriptionUri, edit?.Name ?? current.Name, current, token);
        }

        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(token);
        ConfigurationProfile? latest = await _configurationStore.FindAsync(profile.Id, token);
        if (latest != current || latest.SubscriptionUri?.AbsoluteUri != current.SubscriptionUri.AbsoluteUri)
        {
            if (download is not null) { LogDiscardedSubscriptionDownload(); }
            return false;
        }

        if (edit is not null)
        {
            latest = latest with { Name = edit.Name, SubscriptionUri = edit.SubscriptionUri, RefreshHours = edit.RefreshHours };
        }
        if (download is null)
        {
            await _subscriptionRefresh.UpdateMetadataAsync(latest, token);
        }
        else
        {
            await _subscriptionRefresh.CommitCoreLockedAsync(latest, download, operationLease, token);
        }
        return true;
    }

    private async Task<TResult> RunSubscriptionAsync<TResult>(
        Func<CancellationToken, Task<TResult>> operation,
        CancellationToken cancellationToken)
    {
        using OperationGate.Lease subscriptionLease = await _subscriptionOperationLock.AcquireAsync(cancellationToken);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _runtimeCts.Token);
        CancellationToken token = lifetime.Token;
        try
        {
            await RecoverBeforeSubscriptionAsync(token);
            return await operation(token);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            UpdateSubscriptionState(SubscriptionState.Idle, null);
            throw;
        }
        catch (Exception exception)
        {
            UpdateSubscriptionState(SubscriptionState.Failed, ErrorSanitizer.Sanitize(exception));
            SubscriptionFailed?.Invoke(this, exception);
            throw;
        }
        finally
        {
            _subscriptionScheduler.NotifyScheduleChanged();
        }
    }

    private async Task RecoverBeforeSubscriptionAsync(CancellationToken token)
    {
        if (!File.Exists(_paths.ConfigurationSwitchJournalFile)) { return; }
        using OperationGate.Lease lease = await _operationLock.AcquireAsync(token);
        ConfigurationSwitchJournalLoadResult pending = await _configurationSwitchJournalStore.LoadPendingAsync(token);
        if (pending.Journal is not { } journal)
        {
            if (pending.Message is not null && !pending.WasQuarantined) { throw new InvalidOperationException(pending.Message); }
            return;
        }
        await RecoverPendingSettingsAsync(token);
        if (journal.OnlyCleanupRemains || journal.Source != ConfigurationSwitchSource.SubscriptionRefresh
            || journal.ContentBackupId is null
            || !string.Equals(journal.PreviousConfigurationId, journal.CandidateConfigurationId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_settings.ActiveConfigurationId, journal.PreviousConfigurationId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(pending.Message ?? "上次配置切换需要恢复。请重启 ClashTray 后重试。");
        }

        CoreState observed = Snapshot.Core.State;
        if (observed == CoreState.Running && journal.PreviousCoreWasRunning)
        {
            await RefreshCoreHealthWithRetryAsync(token);
            if (!IsCoreHealthy()) { throw new InvalidOperationException("暂时无法确认原核心，请检查控制器后重试。"); }
        }
        else if (journal.PreviousCoreWasRunning || observed is not (CoreState.Stopped or CoreState.Missing))
        {
            throw new InvalidOperationException("核心状态已变化。请重启 ClashTray 以恢复上次订阅更新。");
        }

        ConfigurationStartupRecovery recovery = CreateConfigurationRecovery(lease);
        ConfigurationRecoveryState state = await recovery.PrepareAsync(token, pending);
        if (!state.ContentRestored || !state.SelectionRestored)
        {
            throw new InvalidOperationException(state.Message ?? "无法恢复订阅备份，请检查配置目录权限后重试。");
        }
        await RefreshConfigurationSnapshotAsync(token);
        state = await recovery.CompleteAsync(state, observed, token);
        if (state.Journal is not null)
        {
            throw new InvalidOperationException(state.Message ?? "订阅恢复未完成，请检查核心状态后重试。");
        }
    }

    private void LogDiscardedSubscriptionDownload()
    {
        _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "info",
            "下载期间订阅已删除或变更，已丢弃下载结果。"));
        UpdateSubscriptionState(SubscriptionState.Idle, null);
    }

    private void UpdateSubscriptionState(SubscriptionState state, string? error)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "error", error));
        }

        _stateStore.Update(snapshot => snapshot with
        {
            Subscription = state,
            ErrorMessage = state == SubscriptionState.Idle ? snapshot.ErrorMessage : error,
            Logs = _logs.Snapshot()
        });
        Publish();
    }

    private void OnScheduledSubscriptionRefreshFailed(ConfigurationProfile profile, Exception exception)
    {
        UpdateSubscriptionState(SubscriptionState.Failed, $"订阅 {profile.Name} 定时刷新失败：{ErrorSanitizer.Sanitize(exception)}");
    }

    private void OnScheduledSubscriptionCycleFailed(Exception exception)
    {
        UpdateSubscriptionState(SubscriptionState.Failed, $"定时订阅任务失败：{ErrorSanitizer.Sanitize(exception)}");
    }
}
