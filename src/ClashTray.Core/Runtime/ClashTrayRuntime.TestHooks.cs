using System.Diagnostics;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{

    internal void AttachControllerForTesting(MihomoApiClient api, bool usingServiceCore, ICoreOwnershipObservationSource observations)
    {
        ArgumentNullException.ThrowIfNull(api);
        _coreLifecycle.SetObservationSource(observations);
        using Process process = Process.GetCurrentProcess();
        int controllerPort = api.ControllerUri.Port;
        SetRuntimeBinding(new CoreRuntimeBinding(
            _settings.ControllerPort,
            controllerPort,
            Guid.NewGuid(),
            Guid.NewGuid(),
            process.Id,
            process.StartTime.ToUniversalTime().Ticks,
            Math.Max(1, _processManager.Generation),
            _settings.HttpPort,
            _settings.SocksPort,
            _settings.MixedPort,
            ControllerReady: true,
            HttpReady: _settings.HttpPort > 0,
            SocksReady: _settings.SocksPort > 0,
            MixedReady: _settings.MixedPort > 0,
            Environment.ProcessPath ?? string.Empty,
            ListenerBindings: CreateLoopbackListenerBindingsForTesting(controllerPort)));
        SetController(api);
        SetServiceOwnershipForTesting(usingServiceCore);
        ConfirmCoreHealth(
            _coreLifecycle.Epoch,
            _processManager.Generation,
            ControllerGeneration);
        _stateStore.Update(snapshot => snapshot with { Core = snapshot.Core with { State = CoreState.Running } });
    }

    private void SetServiceOwnershipForTesting(bool useService)
    {
        if (useService)
        {
            _coreLifecycle.AttachService();
        }
        else
        {
            _coreLifecycle.DetachService();
        }
    }

    internal void SetRuntimeBindingForTesting(CoreRuntimeBinding binding, ICoreOwnershipObservationSource observations)
    {
        bool healthWasConfirmed = CoreHealthConfirmed;
        _coreLifecycle.SetObservationSource(observations);
        // Downstream eligibility tests deliberately inject incomplete facts.
        // Production admission always goes through SetRuntimeBinding instead.
        StoreRuntimeBinding(binding);
        if (healthWasConfirmed)
        {
            ConfirmCoreHealth(_coreLifecycle.Epoch, _processManager.Generation, ControllerGeneration);
        }
    }

    internal void SetShutdownStateForTesting(
        bool serviceOwnsCore,
        CoreState core,
        TunState tun,
        SystemProxyState systemProxy,
        ICoreOwnershipObservationSource observations)
    {
        _coreLifecycle.SetObservationSource(observations);
        SetServiceOwnershipForTesting(serviceOwnsCore);
        if (serviceOwnsCore && core == CoreState.Running && ActiveRuntimeBinding is null)
        {
            using Process process = Process.GetCurrentProcess();
            SetRuntimeBinding(new CoreRuntimeBinding(
                _settings.ControllerPort,
                _settings.ControllerPort,
                Guid.NewGuid(),
                Guid.NewGuid(),
                process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                Math.Max(1, _processManager.Generation),
                _settings.HttpPort,
                _settings.SocksPort,
                _settings.MixedPort,
                ControllerReady: true,
                HttpReady: true,
                SocksReady: true,
                MixedReady: true,
                Environment.ProcessPath ?? string.Empty,
                ListenerBindings: CreateLoopbackListenerBindingsForTesting(_settings.ControllerPort)));
        }

        _confirmedTunState = tun;
        _stateStore.Update(snapshot => snapshot with
        {
            Core = snapshot.Core with { State = core },
            Tun = tun,
            SystemProxy = systemProxy
        });
    }
    internal bool IsCoreHealthConfirmedForTesting => CoreHealthConfirmed;

    internal Task ApplyProgramOverridesForTestingAsync(CancellationToken cancellationToken = default) =>
        ApplyProgramOverridesWithLeaseAsync(coreRunning: IsCoreHealthy(), cancellationToken);

    private List<RuntimeListenerBinding> CreateLoopbackListenerBindingsForTesting(int controllerPort) =>
        CoreStartupReadiness.CreateListenerBindings(controllerPort, MihomoListenerPlanAnalyzer.AnalyzeEffectiveLines(
        [
            "allow-lan: false",
            $"port: {_settings.HttpPort}",
            $"socks-port: {_settings.SocksPort}",
            $"mixed-port: {_settings.MixedPort}"
        ]));

    internal Task<OperationGate.Lease> AcquireSharedOperationForTestingAsync() =>
        _operationLock.AcquireSharedAsync();

    internal void SetCoreStateForTesting(CoreState state) => UpdateCoreState(state, null);

    internal Action? SystemProxyEnableLivenessObservedForTesting { get; set; }

    internal void SignalCoreLossForTesting() => OnProcessStateChanged(null, CoreState.Failed);

    internal Task AwaitSystemProxyRecoveryForTestingAsync() => AwaitQueuedProxyRecoveryAsync();

    internal Task RefreshControllerDataForTestingAsync(CancellationToken cancellationToken = default) =>
        RefreshFromApiAsync(cancellationToken);

    internal Task RefreshPollingDataForTestingAsync(CancellationToken cancellationToken = default) =>
        RefreshPollingDataAsync(cancellationToken);

    internal CoreBindingEpochs CaptureCoreBindingEpochsForTesting() => CaptureCoreBindingEpochs();

    internal async Task<bool> ApplyServiceReconciliationForTestingAsync(
        ServiceCoreReconciliation reconciliation,
        CoreBindingEpochs expected,
        CancellationToken cancellationToken = default) =>
        await ApplyServiceReconciliationAsync(
            reconciliation,
            expected,
            retryCount: 0,
            triggeringFailure: null,
            cancellationToken).ConfigureAwait(false)
        != ServiceReconciliationAction.Stale;

    internal Task RefreshControllerDataForTestingAsync(
        bool includeRulesAndProviders,
        CancellationToken cancellationToken = default) =>
        RefreshFromApiAsync(cancellationToken, includeRulesAndProviders);

    internal async Task RevokeSystemProxyForTestingAsync()
    {
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync();
        await RevokeSystemProxyForCoreLossAsync(operationLease);
    }
}
