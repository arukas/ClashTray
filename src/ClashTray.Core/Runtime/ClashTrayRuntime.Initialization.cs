using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _runtimeCts.Token);
        cancellationToken = lifetime.Token;
        LocalCoreShutdownJournalResult localCoreRecovery;
        SettingsLoadResult settingsLoad;
        ConfigurationRecoveryState recoveryState;
        using (OperationGate.Lease lease = await _operationLock.AcquireAsync(cancellationToken))
        {
            localCoreRecovery = await _localCoreShutdownJournal.RecoverPendingStopAsync(
                _localCoreRecoveryAction,
                cancellationToken);
            settingsLoad = await _settingsCommits.LoadWithStatusAsync(cancellationToken);
            _settings = settingsLoad.Settings;
            await RecoverPendingSettingsAsync(cancellationToken, initializing: true);
            await LoadEndpointCatalogAsync(cancellationToken);
            recoveryState = await RecoverLocalStateAsync(lease, localCoreRecovery.Succeeded,
                settingsLoad.MayHaveLegacySelection, cancellationToken);
        }

        await _networkSwitchRuntimeController.InitializeAsync(cancellationToken);

        if (settingsLoad.Status is SettingsLoadStatus.Recovered
            or SettingsLoadStatus.ReadFailed
            or SettingsLoadStatus.RecoveryFailed)
        {
            _stateStore.Update(snapshot => snapshot with { ErrorMessage = settingsLoad.Message });
            Publish();
        }

        if (!localCoreRecovery.Succeeded)
        {
            string message = $"上次退出后的本地核心恢复未确认：{localCoreRecovery.Detail ?? "原因未知"}；本次启动已跳过自动启动。";
            _stateStore.Update(snapshot => snapshot with { ErrorMessage = message });
            Publish();
        }

        if (!string.IsNullOrWhiteSpace(recoveryState.Message))
        {
            _stateStore.Update(snapshot => snapshot with { ErrorMessage = recoveryState.Message });
            Publish();
        }

        _subscriptionScheduler.Start();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Startup recovery converts journal cleanup, backup restore, and health-confirmation failures into degraded-state messages so initialization always completes.")]
    private async Task<ConfigurationRecoveryState> RecoverLocalStateAsync(
        OperationGate.Lease lease, bool allowAutomaticStart, bool mayHaveLegacySelection, CancellationToken cancellationToken)
    {
        ConfigurationStartupRecovery recovery = CreateConfigurationRecovery(lease);
        ConfigurationRecoveryState recoveryState = await recovery.PrepareAsync(cancellationToken);
        IReadOnlyList<ConfigurationProfile> storedConfigurations =
            await _configurationStore.ListAsync(cancellationToken);

        if (mayHaveLegacySelection && _settings.ActiveConfigurationId is null && _settingsCommits.Failure is null
            && recoveryState is { Journal: null, ContentRestored: true, SelectionRestored: true }
            && storedConfigurations.FirstOrDefault(profile => profile.IsActive) is { } legacy)
        {
            // Replay may already have saved an explicit empty selection. Consult the resulting file.
            SettingsLoadResult loaded = await _settingsCommits.LoadWithStatusAsync(cancellationToken);
            if (loaded.MayHaveLegacySelection && loaded.Settings.ActiveConfigurationId is null)
            {
                try { await SaveConfigurationSelectionAsync(legacy.Id, cancellationToken); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    recoveryState = recoveryState with { SelectionRestored = false,
                        Message = $"无法保存旧版配置选择：{ErrorSanitizer.Sanitize(exception)}" };
                }
            }
        }
        _stateStore.Update(snapshot => ApplyConfigurationSelection(snapshot with
        {
            Core = snapshot.Core with
            {
                State = _coreDiscovery.FindExecutable() is null ? CoreState.Missing : CoreState.Stopped,
                Version = FindCoreVersion()
            },
            SystemProxy = _localDevice.DetectSystemProxyState()
        }, storedConfigurations));
        await ApplyProgramOverridesAsync(coreRunning: false, lease, cancellationToken);
        try
        {
            ServiceResponse serviceStatus = await _localDevice.GetStatusAsync(cancellationToken);
            _stateStore.Update(snapshot => snapshot with
            {
                Tun = AdoptServiceTunState(serviceStatus.Tun),
                Core = snapshot.Core with
                {
                    State = serviceStatus.Core == CoreState.Stopped && snapshot.Core.State == CoreState.Missing
                        ? CoreState.Missing
                        : serviceStatus.Core
                }
            });
            Publish();
            if (serviceStatus.Core == CoreState.Running)
            {
                _coreLifecycle.AttachService();
                if (!TryAdoptServiceController(serviceStatus, out ServiceCommandException? bindingError))
                {
                    UpdateCoreState(
                        CoreState.Failed,
                        bindingError!.Message);
                    StartPolling();
                }
                else
                {
                    try
                    {
                        await RefreshCoreHealthWithRetryAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        MarkCoreHealthUnconfirmed("初始化", exception);
                    }

                    await ApplyProgramOverridesAsync(IsCoreHealthy(), lease, cancellationToken);
                    StartPolling();
                    StartOptionalRefreshInBackground(_api);
                }
            }
            try
            {
                recoveryState = await recovery.CompleteAsync(recoveryState, serviceStatus.Core, cancellationToken);
            }
            catch (InvalidOperationException exception) when (recoveryState.Journal is not null)
            {
                recoveryState = recoveryState with { Message = $"上次配置切换恢复失败（{DescribeSwitchFailure(exception)}）。请检查核心状态后重试。" };
            }
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
            recoveryState = await recovery.DeferAsync(recoveryState);
        }
        Publish();

        if (allowAutomaticStart
            && recoveryState.ContentRestored && recoveryState.SelectionRestored
            && recoveryState.Journal is null
            && ShouldAutomaticallyStartCore(
                _settings,
                Snapshot.Configurations.Any(configuration => configuration.IsActive),
                Snapshot.Core.State))
        {
            await StartCoreCoreAsync(lease, cancellationToken);
        }

        return recoveryState;
    }
}
