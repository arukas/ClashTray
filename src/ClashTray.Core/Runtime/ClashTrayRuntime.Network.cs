using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{

    public Task UpdateNetworkSwitchRulesAsync(
        NetworkSwitchRuleSet rules,
        CancellationToken cancellationToken = default) =>
        UpdateNetworkSwitchRulesCoreAsync(rules, cancellationToken);

    private async Task UpdateNetworkSwitchRulesCoreAsync(
        NetworkSwitchRuleSet rules,
        CancellationToken cancellationToken)
    {
        using (OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken))
        {
            await _networkSwitchRuntimeController.SetRulesAsync(rules, cancellationToken);
        }
    }

    public async Task ClearNetworkSwitchManualOverrideAsync(
        CancellationToken cancellationToken = default)
    {
        using (OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken))
        {
            if (_networkSwitchRuntimeController.IsInitialized)
            {
                _networkSwitchRuntimeController.ClearManualOverride();
            }
        }
    }

    public Task SetModeAsync(ProxyMode mode, CancellationToken cancellationToken = default) =>
        _proxyOps.SetModeAsync(mode, CaptureCurrentEndpointCommandTarget(), cancellationToken);

    public Task SetModeAsync(
        ProxyMode mode,
        EndpointCommandTarget? expectedTarget,
        CancellationToken cancellationToken = default) =>
        _proxyOps.SetModeAsync(
            mode,
            expectedTarget ?? CaptureCurrentEndpointCommandTarget(),
            cancellationToken);

    public Task SetLocalModeAsync(ProxyMode mode, CancellationToken cancellationToken = default) =>
        _proxyOps.SetLocalModeAsync(mode, CaptureLocalEndpointCommandTarget(), cancellationToken);

    public Task SetLocalModeAsync(
        ProxyMode mode,
        EndpointCommandTarget? expectedTarget,
        CancellationToken cancellationToken = default) =>
        _proxyOps.SetLocalModeAsync(
            mode,
            expectedTarget ?? CaptureLocalEndpointCommandTarget(),
            cancellationToken);

    public Task SelectProxyAsync(
        string group,
        string proxy,
        CancellationToken cancellationToken = default) =>
        _proxyOps.SelectProxyAsync(
            group,
            proxy,
            CaptureCurrentEndpointCommandTarget(),
            cancellationToken);

    public Task SelectProxyAsync(
        string group,
        string proxy,
        EndpointCommandTarget? expectedTarget,
        CancellationToken cancellationToken = default) =>
        _proxyOps.SelectProxyAsync(
            group,
            proxy,
            expectedTarget ?? CaptureCurrentEndpointCommandTarget(),
            cancellationToken);

    public Task<int?> TestProxyDelayAsync(string proxy, CancellationToken cancellationToken = default) =>
        _proxyOps.TestProxyDelayAsync(proxy, cancellationToken);

    public Task<IReadOnlyDictionary<string, int?>> TestProxyGroupDelayAsync(
        string group,
        CancellationToken cancellationToken = default) =>
        _proxyOps.TestProxyGroupDelayAsync(group, cancellationToken: cancellationToken);

    public Task<IReadOnlyDictionary<string, int?>> TestProxyGroupDelayAsync(
        string group,
        EndpointCommandTarget expectedTarget,
        CancellationToken cancellationToken = default) =>
        _proxyOps.TestProxyGroupDelayAsync(group, expectedTarget, cancellationToken);

    private async Task CommitGroupDelayResultsAsync(
        MihomoApiClient api,
        long generation,
        IReadOnlyDictionary<string, int?> delays,
        CancellationToken cancellationToken)
    {
        await _dataRefreshLock.WaitAsync(cancellationToken);
        try
        {
            EndpointCommandTarget target = new(EndpointId.Local, generation);
            const string stale = "测速期间核心会话已切换，请重新测速。";
            if (CaptureCurrentEndpointCommandTarget() != target) { throw new InvalidOperationException(stale); }
            ProxyDataResult proxies = await _dataRefresh.TryGetProxyDataAsync(api, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureControllerSession(api, generation, stale);
            if (CaptureCurrentEndpointCommandTarget() != target) { throw new InvalidOperationException(stale); }

            string? LatestDelay(string name, string? previous) => delays.TryGetValue(name, out int? delay)
                ? delay?.ToString(System.Globalization.CultureInfo.InvariantCulture) : previous;
            _stateStore.Update(snapshot => snapshot with
            {
                ProxyGroups = proxies.Groups.Select(item => item with { Delay = LatestDelay(item.Name, item.Delay) }).ToArray(),
                ProxyNodes = proxies.Nodes.Select(item => item with { Delay = LatestDelay(item.Name, item.Delay) }).ToArray()
            });
            Publish();
        }
        finally { _dataRefreshLock.Release(); }
    }

    public async Task SetSystemProxyAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using OperationGate.Lease lease = await _operationLock.AcquireAsync(cancellationToken);
        if (!enabled)
        {
            await DisableSystemProxyCoreAsync(persistPreference: true, cancellationToken);
            return;
        }

        AppSettings previousSettings = _settings;
        bool preferenceWriteStarted = false;
        long originalRevision = Volatile.Read(ref _proxyOwnershipRevision);
        try
        {
            await RecoverPendingSettingsAsync(cancellationToken);
            previousSettings = _settings;
            Interlocked.Increment(ref _proxyIntentRevision);
            if (!previousSettings.SystemProxyEnabled)
            {
                preferenceWriteStarted = true;
                await SaveSettingsForOperationAsync(previousSettings with { SystemProxyEnabled = true }, cancellationToken);
            }

            bool recovered;
            string? listenerError = null;
            if (TryGetConfirmedMixedPort(out int port))
            {
                _stateStore.Update(snapshot => snapshot with { SystemProxy = SystemProxyState.Enabling });
                Publish();
                recovered = await CommitSystemProxyEnableAsync(lease, port, cancellationToken);
            }
            else
            {
                recovered = await RevokeSystemProxyForCoreLossSafelyAsync(lease);
                if (CoreHealthConfirmed) { listenerError = SystemProxyListenerUnavailableMessage; }
            }

            _stateStore.Update(snapshot => snapshot with
            {
                SystemProxy = _localDevice.SystemProxyState,
                ErrorMessage = recovered ? listenerError : snapshot.ErrorMessage
            });
            await ClearNetworkDisableIntentAsync(tun: false, cancellationToken);
            if (preferenceWriteStarted) { _settingsCommits.CompletePrepared(); }
            Publish();
        }
        catch (Exception exception)
        {
            // A failure after commit must not invalidate recovery already queued for that revision.
            if (Volatile.Read(ref _proxyOwnershipRevision) == originalRevision)
            {
                Interlocked.Increment(ref _proxyOwnershipRevision);
            }
            if (preferenceWriteStarted)
            {
                await RestoreSettingsAfterOperationFailureAsync(previousSettings);
            }

            _stateStore.Update(snapshot => snapshot with { SystemProxy = _localDevice.SystemProxyState, ErrorMessage = ErrorSanitizer.Sanitize(exception) });
            Publish();
            ThrowIfSettingsRecoveryIncomplete(exception);
            throw;
        }
    }

    private async Task<bool> CommitSystemProxyEnableAsync(OperationGate.Lease lease, int port, CancellationToken cancellationToken)
    {
        await _localDevice.EnableSystemProxyAsync(port, _settings.BypassList, cancellationToken);
        // Publish ownership first so a later crash queues recovery against the committed revision.
        Interlocked.Increment(ref _proxyOwnershipRevision);
        bool running = Snapshot.Core.State == CoreState.Running;
        SystemProxyEnableLivenessObservedForTesting?.Invoke();
        return running || await RevokeSystemProxyForCoreLossSafelyAsync(lease);
    }

    public async Task SetTunAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await RequestTunOperationAsync(
                enabled,
                persistPreference: true,
                operationLease: null,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<TunState> RequestTunOperationAsync(
        bool enabled,
        bool persistPreference,
        OperationGate.Lease? operationLease,
        CancellationToken cancellationToken) =>
        _tunOperation.RequestAsync(
            enabled,
            (target, token) => SetTunCoreAsync(
                target,
                persistPreference,
                operationLease,
                token),
            cancellationToken);

    private async Task<TunState> SetTunCoreAsync(
        bool enabled,
        bool persistPreference,
        OperationGate.Lease? operationLease,
        CancellationToken cancellationToken)
    {
        OperationGate.Lease? ownedLease = null;
        if (operationLease is null)
        {
            ownedLease = _operationLock.TryAcquire();
            if (ownedLease is null)
            {
                throw new OperationBusyException("TUN");
            }
        }

        if (!enabled)
        {
            try { return await DisableTunCoreAsync(persistPreference, cancellationToken); }
            finally { ownedLease?.Dispose(); }
        }

        AppSettings previousSettings = _settings;
        bool preferenceWriteStarted = false;
        TunState? serviceResponseState = null;
        try
        {
            if (persistPreference)
            {
                await RecoverPendingSettingsAsync(cancellationToken);
                previousSettings = _settings;
            }
            bool preferenceChanged = persistPreference && previousSettings.TunEnabled != enabled;
            _stateStore.Update(snapshot => snapshot with { Tun = enabled ? TunState.Enabling : TunState.Disabling });
            Publish();
            CoreRuntimeBinding binding = ActiveRuntimeBinding
                ?? throw new InvalidOperationException("TUN 操作需要已经确认的 Mihomo 运行绑定。");
            ServiceTunPayload payload = new(
                binding.ControllerPort,
                string.Empty,
                enabled,
                binding.InstanceId,
                binding.OwnerInstanceId);
            ServiceResponse response = await _localDevice.SetTunAsync(payload, cancellationToken)
                .ConfigureAwait(false);
            serviceResponseState = response.Tun;
            if (!response.Succeeded)
            {
                _confirmedTunState = response.Tun;
                _stateStore.Update(snapshot => snapshot with
                {
                    Tun = response.Tun,
                    ErrorMessage = response.Error ?? "TUN 操作失败。"
                });
                Publish();
                throw new ServiceCommandException(
                    response.ErrorCode,
                    response.Error ?? "TUN 操作失败。");
            }

            if (response.Tun != (enabled ? TunState.On : TunState.Off))
            {
                _confirmedTunState = response.Tun;
                _stateStore.Update(snapshot => snapshot with { Tun = response.Tun, ErrorMessage = response.Error });
                Publish();
                throw new ServiceCommandException(
                    response.ErrorCode == ServiceErrorCode.None
                        ? ServiceErrorCode.TunStateUnknown
                        : response.ErrorCode,
                    response.Error ?? "TUN 状态无法确认。");
            }

            if (preferenceChanged)
            {
                preferenceWriteStarted = true;
                await SaveSettingsForOperationAsync(
                    previousSettings with { TunEnabled = enabled },
                    cancellationToken)
                    .ConfigureAwait(false);
            }

            _confirmedTunState = response.Tun;
            _stateStore.Update(snapshot => snapshot with { Tun = response.Tun, ErrorMessage = null });
            if (persistPreference) { await ClearNetworkDisableIntentAsync(tun: true, cancellationToken); }
            if (preferenceChanged) { _settingsCommits.CompletePrepared(); }
            Publish();
            return response.Tun;
        }
        catch (OperationCanceledException exception)
        {
            if (preferenceWriteStarted)
            {
                await RestoreSettingsAfterOperationFailureAsync(previousSettings);
            }

            TunState state = serviceResponseState is TunState confirmedState
                ? confirmedState
                : TunState.Unknown;
            _confirmedTunState = state;
            _stateStore.Update(snapshot => snapshot with
            {
                Tun = state,
                ErrorMessage = serviceResponseState is TunState
                    ? null
                    : "TUN 操作已取消，状态无法确认。"
            });
            Publish();
            ThrowIfSettingsRecoveryIncomplete(exception);
            throw;
        }
        catch (ServiceRequestUnknownException exception)
        {
            if (preferenceWriteStarted)
            {
                await RestoreSettingsAfterOperationFailureAsync(previousSettings);
            }

            _confirmedTunState = TunState.Failed;
            _stateStore.Update(snapshot => snapshot with { Tun = TunState.Failed, ErrorMessage = ErrorSanitizer.Sanitize(exception) });
            Publish();
            ThrowIfSettingsRecoveryIncomplete(exception);
            throw new InvalidOperationException("TUN 操作结果无法确认，请检查服务状态后重试。", exception);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or UnauthorizedAccessException)
        {
            if (preferenceWriteStarted)
            {
                await RestoreSettingsAfterOperationFailureAsync(previousSettings);
            }

            _confirmedTunState = serviceResponseState ?? TunState.Unavailable;
            _stateStore.Update(snapshot => snapshot with { Tun = _confirmedTunState, ErrorMessage = ErrorSanitizer.Sanitize(exception) });
            Publish();
            ThrowIfSettingsRecoveryIncomplete(exception);
            throw new InvalidOperationException("TUN 需要已安装并运行的 ClashTray 服务。", exception);
        }
        catch (Exception exception)
        {
            if (preferenceWriteStarted)
            {
                await RestoreSettingsAfterOperationFailureAsync(previousSettings);
            }

            if (serviceResponseState is TunState responseState)
            {
                _confirmedTunState = responseState;
                _stateStore.Update(snapshot => snapshot with
                {
                    Tun = responseState,
                    ErrorMessage = snapshot.ErrorMessage ?? "TUN 操作结果无法确认。"
                });
            }
            else
            {
                _confirmedTunState = TunState.Failed;
                _stateStore.Update(snapshot => snapshot with { Tun = TunState.Failed });
            }
            Publish();
            ThrowIfSettingsRecoveryIncomplete(exception);
            throw;
        }
        finally
        {
            ownedLease?.Dispose();
        }
    }

    private NetworkSwitchPolicyInput CreateNetworkSwitchPolicyInput(
        NetworkContextSnapshot context,
        NetworkSwitchRuleSet rules) =>
        new(
            rules.AutomaticSwitchingEnabled,
            context,
            rules.Rules,
            rules.DefaultConfigurationId,
            GetActiveConfiguration()?.Id,
            Snapshot.Configurations
                .Select(configuration => configuration.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private void OnNetworkSwitchStatusChanged(object? sender, NetworkSwitchStatus status)
    {
        _stateStore.Update(snapshot => snapshot with { NetworkSwitch = status });
        Publish();
    }

    private void QueueSystemProxyRecovery(CoreLossContext context)
    {
        if (_runtimeCts.IsCancellationRequested)
        {
            return;
        }

        lock (_proxyRecoveryGate)
        {
            if (_proxyRecoveryTask is { IsCompleted: false })
            {
                return;
            }

            _proxyRecoveryTask = Task.Run(() => RevokeSystemProxyForCoreLossWithLeaseAsync(
                context,
                CancellationToken.None));
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Proxy revocation on core loss is safety-critical and must complete even when individual steps fail.")]
    private async Task<bool> RevokeSystemProxyForCoreLossAsync(
        OperationGate.Lease operationLease,
        CoreLossContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (context is { } committedContext && !CanApplyCoreLossRecovery(committedContext))
        {
            return false;
        }

        try
        {
            await ReconcileSystemProxyAsync(coreRunning: false, operationLease, cancellationToken);
            if (_localDevice.SystemProxyState == SystemProxyState.Off)
            {
                return true;
            }
        }
        catch (Exception exception)
        {
            _logs.AddApplicationLog(new LogEntry(
                DateTimeOffset.UtcNow,
                "ClashTray",
                "error",
                $"核心不可用时撤销系统代理失败：{ErrorSanitizer.Sanitize(exception)}"));
        }

        // A non-throwing RestoreRequired result is also incomplete recovery.
        _stateStore.Update(snapshot => snapshot with
        {
            SystemProxy = _localDevice.SystemProxyState,
            ErrorMessage = "核心不可用时撤销系统代理失败，系统代理状态需要恢复。",
            Logs = _logs.Snapshot()
        });
        Publish();
        return false;
    }

    private async Task RevokeSystemProxyForCoreLossWithLeaseAsync(
        CoreLossContext? context = null,
        CancellationToken cancellationToken = default)
    {
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await RevokeSystemProxyForCoreLossAsync(operationLease, context, cancellationToken).ConfigureAwait(false);
    }

    private bool CanApplyCoreLossRecovery(CoreLossContext context) =>
        context.LifecycleEpoch == _coreLifecycle.Epoch
        && context.ProcessGeneration == _processManager.Generation
        && context.ControllerGeneration == ControllerGeneration
        && context.ProxyOwnershipRevision == Volatile.Read(ref _proxyOwnershipRevision)
        && context.ProxyIntentRevision == Volatile.Read(ref _proxyIntentRevision)
        && !context.CoreHealthConfirmed
        && Snapshot.Core.State != CoreState.Running
        && !_runtimeCts.IsCancellationRequested;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Queued proxy recovery is observed best-effort; the awaiting operation must not fail because recovery observation failed.")]
    private async Task AwaitQueuedProxyRecoveryAsync()
    {
        Task? recoveryTask;
        lock (_proxyRecoveryGate)
        {
            recoveryTask = _proxyRecoveryTask;
        }

        if (recoveryTask is null)
        {
            return;
        }

        try
        {
            await recoveryTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _logs.AddApplicationLog(new LogEntry(
                DateTimeOffset.UtcNow,
                "ClashTray",
                "error",
                $"等待系统代理恢复任务失败：{ErrorSanitizer.Sanitize(exception)}"));
            Publish();
        }
    }
}
