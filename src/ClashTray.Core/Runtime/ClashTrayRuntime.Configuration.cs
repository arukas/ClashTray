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

    private ConfigurationStartupRecovery CreateConfigurationRecovery(OperationGate.Lease lease) => new(
        _configurationStore, _configurationSwitchJournalStore, _settingsCommits,
        new ConfigurationRecoveryCoreOperations(token => StartCoreCoreAsync(lease, token),
            token => StopCoreCoreAsync(lease, token), token => RestartCoreCoreAsync(lease, token), IsCoreHealthy));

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
