using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{

    public async Task<ConfigurationProfile> ImportLocalConfigurationAsync(string path, string? name = null, CancellationToken cancellationToken = default)
    {
        ConfigurationProfile profile = await _configurationStore.ImportLocalAsync(path, name, cancellationToken);
        await SetActiveConfigurationAsync(profile.Id, cancellationToken);
        return profile;
    }

    public async Task<ConfigurationProfile> ImportSubscriptionAsync(Uri uri, string? name = null, CancellationToken cancellationToken = default)
    {
        using OperationGate.Lease subscriptionLease = await _subscriptionOperationLock.AcquireAsync(cancellationToken);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _runtimeCts.Token);
        try
        {
            await RecoverBeforeSubscriptionAsync(lifetime.Token);
            UpdateSubscriptionState(SubscriptionState.Downloading, null);
            SubscriptionDownload download = await _configurationStore.DownloadSubscriptionAsync(uri, name, cancellationToken: lifetime.Token);
            using OperationGate.Lease lease = await _operationLock.AcquireAsync(lifetime.Token);
            await RecoverPendingSettingsAsync(lifetime.Token);
            if (string.Equals(download.ProfileId, _settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase)
                && await _configurationStore.FindAsync(download.ProfileId, lifetime.Token) is ConfigurationProfile current)
            {
                // A repeated import can change the active YAML without changing its ID.
                // Use the refresh transaction so a failed apply restores its previous contents.
                ConfigurationProfile refreshed = await _subscriptionRefresh.CommitCoreLockedAsync(
                    current with { Name = download.Name }, download, lease, lifetime.Token);
                SetManualConfigurationOverride(refreshed.Id);
                return refreshed;
            }

            ConfigurationImportResult imported = await _configurationStore.CommitSubscriptionDownloadAsync(
                download, currentProfile: null, lifetime.Token);
            await SetActiveConfigurationCoreAsync(imported.Profile.Id, lease, lifetime.Token);
            UpdateSubscriptionState(SubscriptionState.Succeeded, null);
            return imported.Profile;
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
        using OperationGate.Lease subscriptionLease = await _subscriptionOperationLock.AcquireAsync(cancellationToken);
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _runtimeCts.Token);
        CancellationToken token = lifetime.Token;
        try
        {
            await RecoverBeforeSubscriptionAsync(token);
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

    private ConfigurationStartupRecovery CreateConfigurationRecovery(OperationGate.Lease lease) => new(
        _configurationStore, _configurationSwitchJournalStore, _settingsCommits,
        new ConfigurationRecoveryCoreOperations(token => StartCoreCoreAsync(lease, token),
            token => StopCoreCoreAsync(lease, token), token => RestartCoreCoreAsync(lease, token), IsCoreHealthy));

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

    public async Task ReloadConfigurationAsync(ConfigurationProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.SubscriptionUri is not null)
        {
            await RefreshSubscriptionAsync(profile, cancellationToken);
            return;
        }

        using (OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken))
        {
            await RecoverPendingSettingsAsync(cancellationToken);
            ConfigurationProfile current = await _configurationStore.FindAsync(profile.Id, cancellationToken)
                ?? throw new FileNotFoundException("Configuration profile not found.");
            await _configurationStore.ReloadAsync(current, cancellationToken);
            bool isActive = string.Equals(profile.Id, _settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase);
            if (isActive)
            {
                await ExecuteConfigurationSwitchAsync(
                    ConfigurationSwitchRequest.Create(
                        ConfigurationSwitchSource.Manual,
                        profile.Id,
                        restartCore: Snapshot.Core.State == CoreState.Running,
                        forceApply: true),
                    operationLease,
                    cancellationToken);
            }
            else
            {
                await RefreshConfigurationSnapshotAsync(cancellationToken);
            }
        }
    }

    public async Task SetActiveConfigurationAsync(string id, CancellationToken cancellationToken = default)
    {
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken);
        await SetActiveConfigurationCoreAsync(id, operationLease, cancellationToken);
    }

    private async Task SetActiveConfigurationCoreAsync(string id, OperationGate.Lease operationLease, CancellationToken cancellationToken)
    {
        ConfigurationSwitchResult result = await ExecuteConfigurationSwitchAsync(
            ConfigurationSwitchRequest.Create(ConfigurationSwitchSource.Manual, id),
            operationLease,
            cancellationToken);
        if (result.Outcome == ConfigurationSwitchOutcome.NoOp)
        {
            await RefreshConfigurationSnapshotAsync(cancellationToken);
        }

        SetManualConfigurationOverride(id);
    }

    private void SetManualConfigurationOverride(string id)
    {
        if (_networkSwitchRuntimeController.IsInitialized)
        {
            _networkSwitchRuntimeController.SetManualOverrideForCurrentNetwork(id);
        }
    }

    private async Task<ConfigurationSwitchResult> ExecuteConfigurationSwitchAsync(
        ConfigurationSwitchRequest request,
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        await RecoverPendingSettingsAsync(cancellationToken);
        ConfigurationSwitchResult result = await _configurationSwitchCoordinator.ExecuteAsync(
            request, CreateConfigurationSwitchOperations(operationLease), cancellationToken);
        if (result.CleanupWarning is { } warning)
        {
            _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "warning", warning));
        }

        ThrowIfConfigurationSwitchFailed(result);
        return result;
    }

    private async Task<ConfigurationSwitchResult> ExecuteConfigurationSwitchWithLeaseAsync(
        ConfigurationSwitchRequest request,
        CancellationToken cancellationToken)
    {
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await ExecuteConfigurationSwitchAsync(request, operationLease, cancellationToken).ConfigureAwait(false);
    }

    private static void ThrowIfConfigurationSwitchFailed(ConfigurationSwitchResult result)
    {
        switch (result.Outcome)
        {
            case ConfigurationSwitchOutcome.NoOp:
            case ConfigurationSwitchOutcome.Committed:
                return;
            case ConfigurationSwitchOutcome.Rejected when result.ErrorCode == ErrorCode.ConfigurationSwitchTargetNotFound:
                throw new FileNotFoundException("Configuration profile not found.");
            case ConfigurationSwitchOutcome.Rejected when result.ErrorCode == ErrorCode.ConfigurationSwitchRecoveryRequired:
                throw new InvalidOperationException(result.Failure?.Message ?? "上一个配置切换尚未完成恢复，请先重启 ClashTray 后再试。", result.Failure);
            case ConfigurationSwitchOutcome.RolledBack when result.Failure is OperationCanceledException cancellation:
                throw cancellation;
            case ConfigurationSwitchOutcome.RolledBack:
                throw new InvalidOperationException($"配置切换失败，已恢复旧配置。{DescribeSwitchFailure(result.Failure)}", result.Failure);
            case ConfigurationSwitchOutcome.RollbackFailed:
                List<Exception> failures = new List<Exception>();
                if (result.Failure is not null)
                {
                    failures.Add(result.Failure);
                }

                if (result.RollbackFailure is not null)
                {
                    failures.Add(result.RollbackFailure);
                }

                throw new InvalidOperationException(
                    $"配置切换失败（{DescribeSwitchFailure(result.Failure)}），旧配置恢复失败（{DescribeSwitchFailure(result.RollbackFailure)}）。请检查核心和 TUN 状态后重试。",
                    new AggregateException(failures));
            default:
                throw new InvalidOperationException($"配置切换失败：{result.ErrorCode}。");
        }
    }

    private static string DescribeSwitchFailure(Exception? exception) => exception switch
    {
        TimeoutException => "核心响应超时",
        HttpRequestException => "无法连接 Mihomo 控制器",
        UnauthorizedAccessException => "无法访问配置文件，请检查目录权限",
        IOException => "无法读写配置文件，请检查磁盘空间和文件占用",
        InvalidOperationException or InvalidDataException => ErrorSanitizer.Sanitize(exception),
        _ => "请查看应用日志"
    };

    private async Task RefreshConfigurationSnapshotAsync(
        CancellationToken cancellationToken,
        bool publish = true)
    {
        IReadOnlyList<ConfigurationProfile> configurations = await _configurationStore.ListAsync(cancellationToken);
        _stateStore.Update(snapshot => ApplyConfigurationSelection(snapshot, configurations));
        if (publish)
        {
            Publish();
        }
    }

    private RuntimeSnapshot ApplyConfigurationSelection(RuntimeSnapshot snapshot, IReadOnlyList<ConfigurationProfile> configurations)
    {
        string? selectedId = _settings.ActiveConfigurationId;
        ConfigurationProfile[] rows = configurations.Select(profile =>
        {
            bool selected = string.Equals(profile.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            return profile.IsActive == selected ? profile : profile with { IsActive = selected };
        }).ToArray();
        return snapshot with
        {
            Configurations = rows,
            Core = snapshot.Core with { ConfigurationName = rows.FirstOrDefault(profile => profile.IsActive)?.Name }
        };
    }

    private async Task PromoteConfigurationInMemoryAsync(
        ConfigurationProfile candidate,
        CancellationToken cancellationToken)
    {
        _settings = _settings with { ActiveConfigurationId = candidate.Id };
        await RefreshConfigurationSnapshotAsync(cancellationToken, publish: false);
    }

    private async Task CommitConfigurationSelectionAsync(
        ConfigurationProfile candidate,
        CancellationToken cancellationToken)
    {
        await SaveConfigurationSelectionAsync(candidate.Id, cancellationToken);
        await RefreshConfigurationSnapshotAsync(cancellationToken);
    }

    private async Task RestoreConfigurationSelectionAsync(
        ConfigurationSwitchRuntimeState previousState,
        CancellationToken cancellationToken)
    {
        await SaveConfigurationSelectionAsync(previousState.ActiveConfigurationId, cancellationToken);
        await RefreshConfigurationSnapshotAsync(cancellationToken, publish: false);
    }

    private Task SaveConfigurationSelectionAsync(string? id, CancellationToken cancellationToken) =>
        _settingsCommits.SaveSelectionAsync(id, cancellationToken);
    public async Task DeleteConfigurationAsync(ConfigurationProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        using (OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken))
        {
            await RecoverPendingSettingsAsync(cancellationToken);
            ConfigurationProfile? current = await _configurationStore.FindAsync(profile.Id, cancellationToken);
            if (current is null)
            {
                return;
            }

            bool wasActive = string.Equals(current.Id, _settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase);
            if (wasActive)
            {
                if (Snapshot.Core.State == CoreState.Running) { await StopCoreCoreAsync(operationLease, cancellationToken); }
                await SaveConfigurationSelectionAsync(null, cancellationToken);
            }
            try
            {
                await _configurationStore.DeleteAsync(current, cancellationToken);
            }
            catch (Exception failure) when (wasActive)
            {
                try
                {
                    if (File.Exists(current.Path)) { await SaveConfigurationSelectionAsync(current.Id, CancellationToken.None); }
                    await RefreshConfigurationSnapshotAsync(CancellationToken.None);
                }
                catch (Exception recoveryFailure)
                {
                    throw new InvalidOperationException("删除配置失败，且无法确认当前配置选择。", new AggregateException(failure, recoveryFailure));
                }
                throw;
            }

            await RefreshConfigurationSnapshotAsync(CancellationToken.None);
        }

        _subscriptionScheduler.NotifyScheduleChanged();
    }

    private ConfigurationProfile? GetActiveConfiguration() =>
        Snapshot.Configurations.FirstOrDefault(configuration => configuration.IsActive)
        ?? Snapshot.Configurations.FirstOrDefault(configuration => string.Equals(configuration.Id, _settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase));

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

    private ConfigurationSwitchOperations CreateConfigurationSwitchOperations(OperationGate.Lease lease)
    {
        CoreRuntimeBinding? original = ActiveRuntimeBinding;
        return new(lease, _configurationStore, () => _settings, CaptureConfigurationSwitchStateAsync,
            new ConfigurationSwitchEffects(StopCoreCoreAsync,
                (operationLease, token) => StartCoreCoreAsync(operationLease, token), RestartCoreCoreAsync,
                PromoteConfigurationInMemoryAsync, CommitConfigurationSelectionAsync,
                RestoreConfigurationSelectionAsync, IsCoreHealthy, Publish,
                (operationLease, token) => RecoverFailedStopAsync(original, operationLease, token), TryReloadSubscriptionAsync));
    }

    private async Task RecoverFailedStopAsync(CoreRuntimeBinding? original, OperationGate.Lease lease, CancellationToken token)
    {
        if (Snapshot.Core.State == CoreState.Stopped)
        {
            await StartCoreCoreAsync(lease, token);
            return;
        }
        if (original is null || !ReferenceEquals(original, ActiveRuntimeBinding) || Snapshot.Core.State != CoreState.Running)
        {
            throw new InvalidOperationException("原核心的运行状态无法确认。");
        }
        await RefreshCoreHealthWithRetryAsync(token);
        if (!IsCoreHealthy() || !ReferenceEquals(original, ActiveRuntimeBinding))
        {
            throw new InvalidOperationException("原核心未通过健康检查。");
        }
        StartPolling();
        await ApplyProgramTunPreferenceAsync(lease, token);
        await ReconcileSystemProxyAsync(coreRunning: true, lease, token);
        StartOptionalRefreshInBackground(_api);
    }

    private Task<ConfigurationSwitchRuntimeState> CaptureConfigurationSwitchStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RuntimeSnapshot snapshot = Snapshot;
        AppSettings settings = _settings;
        return Task.FromResult(new ConfigurationSwitchRuntimeState(settings.ActiveConfigurationId,
            snapshot.Core.State == CoreState.Running, settings.SystemProxyEnabled, snapshot.SystemProxy,
            settings.TunEnabled, snapshot.Tun, ControllerGeneration, settings));
    }
}
