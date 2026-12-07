using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    private void StartPolling()
    {
        if (_pollingTask is { IsCompleted: false })
        {
            return;
        }

        _pollingTask = Task.Run(RunPollingAsync, CancellationToken.None);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The background polling loop must survive transient endpoint failures; failures degrade to the last confirmed snapshot.")]
    private async Task RunPollingAsync()
    {
        TimeSpan retryDelay = TimeSpan.FromSeconds(2);
        int retryCount = 0;
        while (ShouldContinuePolling())
        {
            CoreBindingEpochs? pollingEpochs = null;
            try
            {
                await Task.Delay(retryDelay, _runtimeCts.Token);
                if (!ShouldContinuePolling())
                {
                    break;
                }

                if (_coreLifecycle.UsingServiceCore && _api is null)
                {
                    CoreBindingEpochs epochs = CaptureCoreBindingEpochs();
                    ServiceCoreReconciliation reconciliation = await _coreLifecycle.ObserveServiceAsync(
                        hasController: false,
                        ActiveRuntimeBinding,
                        _runtimeCts.Token).ConfigureAwait(false);
                    ServiceReconciliationAction action = await ApplyServiceReconciliationAsync(
                        reconciliation,
                        epochs,
                        retryCount,
                        triggeringFailure: null,
                        _runtimeCts.Token).ConfigureAwait(false);
                    if (action is ServiceReconciliationAction.Stale or ServiceReconciliationAction.Retry)
                    {
                        retryDelay = IncreaseRetryDelay(retryDelay);
                        continue;
                    }

                    if (action == ServiceReconciliationAction.Stop)
                    {
                        break;
                    }
                }

                pollingEpochs = CaptureCoreBindingEpochs();
                await RefreshPollingDataAsync(_runtimeCts.Token);
                await ApplyProgramOverridesWithLeaseAsync(
                    coreRunning: true,
                    cancellationToken: _runtimeCts.Token);
                retryDelay = TimeSpan.FromSeconds(2);
                retryCount = 0;
            }
            catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
            {
                break;
            }
            catch (RuntimeQuiescingException) when (_runtimeCts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                if (pollingEpochs is { } failedEpochs && !IsCurrentServiceReconciliation(failedEpochs))
                {
                    continue;
                }

                retryCount++;
                if (!_coreLifecycle.UsingServiceCore)
                {
                    if (_processManager.State == CoreState.Running)
                    {
                        await RevokeSystemProxyForCoreLossWithLeaseAsync();
                        MarkCoreHealthUnconfirmed("轮询", exception, retryCount);
                        retryDelay = IncreaseRetryDelay(retryDelay);
                        continue;
                    }

                    // Polling can be the first observer of an exited process when
                    // the exit event was missed; commit the CoreLost fact instead
                    // of silently abandoning the loop on a stale Running snapshot.
                    bool unexpectedCoreLost = Snapshot.Core.State is CoreState.Running or CoreState.Starting;
                    if (unexpectedCoreLost)
                    {
                        SetController(null);
                    }

                    await _logs.StopLogStreamAsync();
                    UpdateCoreState(CoreState.Failed, "Mihomo 进程已退出", unexpectedCoreLost);
                    break;
                }

                CoreBindingEpochs epochs = pollingEpochs ?? CaptureCoreBindingEpochs();
                ServiceCoreReconciliation reconciliation;
                try
                {
                    reconciliation = await _coreLifecycle.ObserveServiceAsync(
                        hasController: _api is not null,
                        ActiveRuntimeBinding,
                        _runtimeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
                {
                    break;
                }

                ServiceReconciliationAction action = await ApplyServiceReconciliationAsync(
                    reconciliation,
                    epochs,
                    retryCount,
                    exception,
                    _runtimeCts.Token).ConfigureAwait(false);
                if (action == ServiceReconciliationAction.Stop)
                {
                    break;
                }

                retryDelay = IncreaseRetryDelay(retryDelay);
            }
        }
    }

    private enum ServiceReconciliationAction
    {
        Stale,
        Ready,
        Retry,
        Stop
    }

    /// <summary>
    /// Applies a typed service observation under the existing operation gate.
    /// The captured binding epochs are checked after admission so a status
    /// response that arrived after a controller switch can never replace the
    /// current session, detach the new binding or revoke the proxy for it.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Proxy revocation is safety-critical and reports failure through the typed action instead of escaping the polling loop.")]
    private async Task<ServiceReconciliationAction> ApplyServiceReconciliationAsync(
        ServiceCoreReconciliation reconciliation,
        CoreBindingEpochs expected,
        int retryCount,
        Exception? triggeringFailure,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reconciliation);
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!IsCurrentServiceReconciliation(expected))
        {
            return ServiceReconciliationAction.Stale;
        }

        switch (reconciliation.Status)
        {
            case ServiceCoreReconciliationStatus.ServiceUnavailable:
                SetController(null);
                SetRuntimeBinding(null);
                await _logs.StopLogStreamAsync().ConfigureAwait(false);
                await RevokeSystemProxyForCoreLossAsync(operationLease, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                _confirmedTunState = TunState.Unavailable;
                _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                MarkCoreHealthUnconfirmed(
                    "服务重连",
                    triggeringFailure
                        ?? reconciliation.ServiceFailure
                        ?? new TimeoutException(reconciliation.Message ?? "ClashTray 服务不可达。"),
                    retryCount);
                return ServiceReconciliationAction.Retry;

            case ServiceCoreReconciliationStatus.InvalidBinding:
                SetController(null);
                SetRuntimeBinding(null);
                await _logs.StopLogStreamAsync().ConfigureAwait(false);
                await RevokeSystemProxyForCoreLossAsync(operationLease, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (reconciliation.Response is { } invalidResponse)
                {
                    _stateStore.Update(snapshot => snapshot with
                    {
                        Tun = AdoptServiceTunState(invalidResponse.Tun)
                    });
                }

                MarkCoreHealthUnconfirmed(
                    "服务重连",
                    reconciliation.BindingError
                        ?? new InvalidOperationException(reconciliation.Message ?? "服务运行绑定无效。"),
                    retryCount);
                return ServiceReconciliationAction.Retry;

            case ServiceCoreReconciliationStatus.CoreRunning:
                if (reconciliation.Response is { } runningResponse)
                {
                    _stateStore.Update(snapshot => snapshot with
                    {
                        Tun = AdoptServiceTunState(runningResponse.Tun)
                    });
                }

                if (triggeringFailure is not null)
                {
                    await RevokeSystemProxyForCoreLossAsync(operationLease, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    MarkCoreHealthUnconfirmed("控制器重连", triggeringFailure, retryCount);
                    return ServiceReconciliationAction.Retry;
                }

                return ServiceReconciliationAction.Ready;

            case ServiceCoreReconciliationStatus.ReattachRequired:
                if (reconciliation.Binding is not { } binding)
                {
                    return ServiceReconciliationAction.Stale;
                }

                SetRuntimeBinding(binding);
                SetController(CreateApiClient());
                if (reconciliation.Response is { } adoptedResponse)
                {
                    SetCoreRunningPendingHealth(adoptedResponse.Tun);
                }

                if (triggeringFailure is not null)
                {
                    await RevokeSystemProxyForCoreLossAsync(operationLease, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    MarkCoreHealthUnconfirmed("控制器重连", triggeringFailure, retryCount);
                    return ServiceReconciliationAction.Retry;
                }

                return ServiceReconciliationAction.Ready;

            case ServiceCoreReconciliationStatus.CoreNotRunning:
                SetController(null);
                SetRuntimeBinding(null);
                await _logs.StopLogStreamAsync().ConfigureAwait(false);
                await RevokeSystemProxyForCoreLossAsync(operationLease, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (reconciliation.Response is not { } stoppedResponse)
                {
                    return ServiceReconciliationAction.Retry;
                }

                _stateStore.Update(snapshot => snapshot with
                {
                    Tun = AdoptServiceTunState(stoppedResponse.Tun)
                });
                if (_coreLifecycle.AwaitingServiceStart)
                {
                    UpdateCoreState(CoreState.Failed, "服务核心启动结果仍未确认，正在等待后台状态收敛。");
                    return ServiceReconciliationAction.Retry;
                }

                if (stoppedResponse.Core is CoreState.Stopped or CoreState.Failed)
                {
                    UpdateCoreState(
                        stoppedResponse.Core,
                        stoppedResponse.Core == CoreState.Failed ? "Mihomo 服务进程已停止" : null);
                    return ServiceReconciliationAction.Stop;
                }

                UpdateCoreState(stoppedResponse.Core, "核心状态暂时无法确认，正在等待服务完成状态同步。");
                return ServiceReconciliationAction.Retry;

            default:
                return ServiceReconciliationAction.Stale;
        }
    }

    private bool IsCurrentServiceReconciliation(CoreBindingEpochs expected) =>
        !_runtimeCts.IsCancellationRequested
        && expected.LifecycleEpoch == _coreLifecycle.Epoch
        && expected.ProcessGeneration == _processManager.Generation
        && expected.ControllerGeneration == ControllerGeneration;

    private bool ShouldContinuePolling() =>
        !_runtimeCts.IsCancellationRequested
        && (_coreLifecycle.UsingServiceCore || (_api is not null && _processManager.State == CoreState.Running));

    private bool TryAdoptServiceController(ServiceResponse status, out ServiceCommandException? error)
    {
        ServiceBindingAdmission admission = ServiceCoreReconciler.Admit(status);
        if (admission is ServiceBindingAdmission.Rejected rejected)
        {
            SetController(null);
            SetRuntimeBinding(null);
            error = rejected.Error;
            return false;
        }

        StoreRuntimeBinding(admission.RequireBinding());
        SetController(CreateApiClient());
        error = null;
        return true;
    }

    private static TimeSpan IncreaseRetryDelay(TimeSpan current) =>
        TimeSpan.FromSeconds(Math.Min(30, Math.Max(2, current.TotalSeconds * 2)));
}
