using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Startup recovery converts journal cleanup, backup restore, and health-confirmation failures into degraded-state messages so initialization always completes.")]
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        LocalCoreShutdownJournalResult localCoreRecovery = await _localCoreShutdownJournal.RecoverPendingStopAsync(
            _localCoreRecoveryAction,
            cancellationToken);
        SettingsLoadResult settingsLoad = await _settingsCommits.LoadWithStatusAsync(cancellationToken);
        _settings = settingsLoad.Settings;
        await RecoverPendingSettingsAsync(cancellationToken, initializing: true);
        await LoadEndpointCatalogAsync(cancellationToken);
        ConfigurationStartupRecovery recovery = new(
            _configurationStore, _configurationSwitchJournalStore, _settingsCommits,
            new ConfigurationRecoveryCoreOperations(StartCoreAsync, StopCoreAsync, RestartCoreAsync, IsCoreHealthy));
        ConfigurationRecoveryState recoveryState = await recovery.PrepareAsync(cancellationToken);
        IReadOnlyList<ConfigurationProfile> storedConfigurations =
            await _configurationStore.ListAsync(cancellationToken);

        string? activeConfigurationId = _settings.ActiveConfigurationId
            ?? storedConfigurations.FirstOrDefault(configuration => configuration.IsActive)?.Id;
        ConfigurationProfile[] configurations = storedConfigurations
            .Select(configuration => configuration with
            {
                IsActive = string.Equals(configuration.Id, activeConfigurationId, StringComparison.OrdinalIgnoreCase)
            })
            .ToArray();
        _stateStore.Update(snapshot => snapshot with
        {
            Configurations = configurations,
            Core = snapshot.Core with
            {
                State = _coreDiscovery.FindExecutable() is null ? CoreState.Missing : CoreState.Stopped,
                Version = FindCoreVersion()
            },
            SystemProxy = _localDevice.DetectSystemProxyState()
        });
        await ApplyProgramOverridesWithLeaseAsync(coreRunning: false, cancellationToken: cancellationToken);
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

                    await ApplyProgramOverridesWithLeaseAsync(
                        coreRunning: IsCoreHealthy(),
                        cancellationToken: cancellationToken);
                    StartPolling();
                    StartOptionalRefreshInBackground(_api);
                }
            }
            recoveryState = await recovery.CompleteAsync(recoveryState, serviceStatus.Core, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or UnauthorizedAccessException)
        {
            _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
            recoveryState = await recovery.DeferAsync(recoveryState);
        }
        Publish();

        if (localCoreRecovery.Succeeded
            && recoveryState.Journal is null
            && ShouldAutomaticallyStartCore(
                _settings,
                configurations.Any(configuration => configuration.IsActive),
                Snapshot.Core.State))
        {
            await StartCoreAsync(cancellationToken);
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
}
