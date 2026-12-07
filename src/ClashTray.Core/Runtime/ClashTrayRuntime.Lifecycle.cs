using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    public Task StartCoreAsync(CancellationToken cancellationToken = default) =>
        AdmitCoreLifecycleAsync(
            "核心",
            (operationLease, token) => StartCoreCoreAsync(operationLease, token, useAvailableControllerPortOnce: false),
            cancellationToken);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "This public one-time UI operation returns a typed failed outcome for any unexpected startup exception so the caller cannot mistake normal Task completion for success.")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The acquired lifecycle lease is disposed by the using scope on every non-null path; a null lease means no ownership was acquired.")]
    public async Task<CoreStartOperationResult> StartCoreUsingAvailableControllerPortOnceAsync(
        CancellationToken cancellationToken = default)
    {
        Guid operationId = Guid.NewGuid();
        if (cancellationToken.IsCancellationRequested)
        {
            return new CoreStartOperationResult(operationId, CoreStartOutcome.Cancelled);
        }

        OperationGate.Lease? lease = _operationLock.TryAcquire();
        if (lease is null)
        {
            return new CoreStartOperationResult(operationId, CoreStartOutcome.Busy);
        }

        using (lease)
        {
            if (Snapshot.Core.State == CoreState.Running && !_coreLifecycle.AwaitingServiceStart)
            {
                return new CoreStartOperationResult(
                    operationId,
                    CoreStartOutcome.AlreadyRunning,
                    ActiveRuntimeBinding?.ControllerPort);
            }

            CoreStartFailure? failure;
            try
            {
                failure = await StartCoreCoreAsync(lease, cancellationToken, useAvailableControllerPortOnce: true)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new CoreStartOperationResult(operationId, CoreStartOutcome.Cancelled,
                    ErrorCode: ServiceErrorCode.OperationCancelled,
                    DispatchState: _coreLifecycle.UsingServiceCore ? ServiceDispatchState.DispatchedAwaitingResult : ServiceDispatchState.Completed);
            }
            catch (Exception exception)
            {
                return CoreStartFailure.FromException(exception).ForOperation(operationId);
            }

            if (failure is not null)
            {
                return failure.ForOperation(operationId);
            }

            CoreRuntimeBinding? binding = ActiveRuntimeBinding;
            if (Snapshot.Core.State == CoreState.Running
                && CoreHealthConfirmed
                && binding is { ControllerReady: true, ControllerPort: >= 1 and <= 65535 })
            {
                return new CoreStartOperationResult(
                    operationId,
                    CoreStartOutcome.Started,
                    binding.ControllerPort);
            }

            return new CoreStartFailure(CoreStartOutcome.Failed,
                Snapshot.Core.ErrorMessage ?? "核心启动操作结束时未确认运行绑定。").ForOperation(operationId);
        }
    }

    private async Task AdmitCoreLifecycleAsync(
        string operationName,
        Func<OperationGate.Lease, CancellationToken, Task> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        OperationGate.Lease? lease = _operationLock.TryAcquire();
        if (lease is null)
        {
            throw new OperationBusyException(operationName);
        }

        using (lease)
        {
            await operation(lease, cancellationToken).ConfigureAwait(false);
        }
    }

    // Core-loss proxy revocation is safety-critical cleanup and must not be
    // skipped because the caller's token was cancelled mid-operation. Mirror
    // the startup-timeout cleanup path by running it under its own bounded
    // token instead of the caller's, like the shutdown path's
    // CancellationToken.None.
    private async Task<bool> RevokeSystemProxyForCoreLossSafelyAsync(OperationGate.Lease operationLease)
    {
        using CancellationTokenSource cleanupDeadline = new(TimeSpan.FromSeconds(10));
        return await RevokeSystemProxyForCoreLossAsync(
            operationLease,
            context: null,
            cancellationToken: cleanupDeadline.Token).ConfigureAwait(false);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Core start must end in a typed Failed state with the system proxy revoked; unexpected failures are sanitized into the snapshot instead of escaping the operation boundary.")]
    private async Task<CoreStartFailure?> StartCoreCoreAsync(
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken,
        bool useAvailableControllerPortOnce = false)
    {
        using CancellationTokenSource coreStartupDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        coreStartupDeadline.CancelAfter(_coreStartupBudget);
        CancellationToken coreStartOperationToken = coreStartupDeadline.Token;
        bool localCoreStarted = false;
        try
        {
            if (_coreLifecycle.AwaitingServiceStart)
            {
                StartPolling();
                return CoreStartFailure.UnconfirmedServiceStart(
                    Snapshot.Core.ErrorMessage ?? "正在核对已发送的服务核心启动请求。", cancellationToken, coreStartOperationToken);
            }
            if (Snapshot.Core.State == CoreState.Running)
            {
                return null;
            }

            _coreLifecycle.BeginTransition();
            SetController(null);
            SetRuntimeBinding(null);

            ConfigurationProfile? profile = GetActiveConfiguration();
            string? executable = _coreDiscovery.FindExecutable();
            if (executable is null)
            {
                UpdateCoreState(CoreState.Missing, "未找到 Mihomo 核心，请在设置中安装或选择 mihomo.exe");
                await RevokeSystemProxyForCoreLossSafelyAsync(operationLease);
                return new CoreStartFailure(CoreStartOutcome.CoreMissing, Snapshot.Core.ErrorMessage!);
            }

            if (profile is null)
            {
                UpdateCoreState(CoreState.Failed, "请先导入一个 Mihomo 配置");
                await RevokeSystemProxyForCoreLossSafelyAsync(operationLease);
                return new CoreStartFailure(CoreStartOutcome.ConfigurationMissing, Snapshot.Core.ErrorMessage!);
            }

            UpdateCoreState(CoreState.Validating, null);
            CoreStartupPlan plan = await CoreStartupPlan.PrepareAsync(
                _paths, _settings, executable, profile.Path, useAvailableControllerPortOnce, coreStartOperationToken)
                .ConfigureAwait(false);
            UpdateCoreState(CoreState.Starting, null);
            ServiceStartDecision decision = await _coreLifecycle.TryStartServiceAsync(
                plan.ServicePayload, coreStartOperationToken, _runtimeCts.Token).ConfigureAwait(false);
            if (decision is ServiceStartDecision.AwaitConfirmation pending)
            {
                UpdateCoreState(CoreState.Failed, pending.Message);
                StartPolling();
                return CoreStartFailure.UnconfirmedServiceStart(pending.Message, cancellationToken, coreStartOperationToken);
            }

            TunState observedTun = TunState.Unavailable;
            if (decision is ServiceStartDecision.Reply { Response: var serviceResponse })
            {
                if (!serviceResponse.Succeeded)
                {
                    throw new ServiceCommandException(serviceResponse.ErrorCode,
                        serviceResponse.Error ?? "ClashTray 服务无法启动 Mihomo。", serviceResponse.DispatchState);
                }

                observedTun = serviceResponse.Tun;
                ServiceBindingAdmission admission = ServiceCoreReconciler.Admit(serviceResponse, plan.Settings.ControllerPort);
                StoreRuntimeBinding(admission.RequireBinding());
            }
            else if (decision is ServiceStartDecision.UseLocal)
            {
                CoreRuntimeBinding? binding = await _coreLifecycle.LocalStartup.StartAsync(
                    plan, _httpClient, _controllerApiFactory,
                    exception => _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "error",
                        $"启动失败后的本地核心清理未确认：{ErrorSanitizer.Sanitize(exception)}")),
                    coreStartOperationToken).ConfigureAwait(false);
                if (binding is null)
                {
                    UpdateCoreState(CoreState.Failed, "Mihomo 配置验证失败");
                    return new CoreStartFailure(CoreStartOutcome.InvalidConfiguration,
                        Snapshot.Core.ErrorMessage!, ServiceErrorCode.InvalidConfiguration);
                }
                localCoreStarted = true;
                SetRuntimeBinding(binding);
            }
            else
            {
                throw new InvalidOperationException("无法识别服务启动结果。");
            }

            SetController(CreateApiClient());
            SetCoreRunningPendingHealth(observedTun);
            CoreStartFailure? healthFailure = null;
            try
            {
                await RefreshCoreHealthWithRetryAsync(coreStartOperationToken);
            }
            catch (OperationCanceledException exception)
            {
                if (localCoreStarted && !_coreLifecycle.UsingServiceCore)
                {
                    await StopUnreadyLocalCoreAsync().ConfigureAwait(false);
                }
                else if (!_runtimeCts.IsCancellationRequested)
                {
                    MarkCoreHealthUnconfirmed("启动取消后同步", exception);
                    StartPolling();
                    StartOptionalRefreshInBackground(_api);
                }

                throw;
            }
            catch (Exception exception)
            {
                MarkCoreHealthUnconfirmed("启动", exception);
                healthFailure = CoreStartFailure.FromException(exception);
            }

            await ApplyProgramOverridesAsync(
                coreRunning: IsCoreHealthy(),
                cancellationToken: coreStartOperationToken,
                operationLease: operationLease);
            coreStartOperationToken.ThrowIfCancellationRequested();
            StartPolling();
            StartOptionalRefreshInBackground(_api);
            return healthFailure;
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested
            && coreStartupDeadline.IsCancellationRequested)
        {
            if (localCoreStarted && !_coreLifecycle.UsingServiceCore)
            {
                await StopUnreadyLocalCoreAsync().ConfigureAwait(false);
                localCoreStarted = false;
            }

            string failureMessage = $"Mihomo 核心启动事务超过 {_coreStartupBudget.TotalSeconds:0} 秒。";
            if (exception is ListenerReadinessCancelledException readinessCancelled)
            {
                failureMessage += $" {readinessCancelled.Diagnostic}";
            }
            try
            {
                using CancellationTokenSource cleanupDeadline = new(TimeSpan.FromSeconds(10));
                await RevokeSystemProxyForCoreLossAsync(
                    operationLease,
                    cancellationToken: cleanupDeadline.Token).ConfigureAwait(false);
            }
            catch (Exception restoreException)
            {
                failureMessage += $" 系统代理恢复未确认：{ErrorSanitizer.Sanitize(restoreException)}";
            }

            UpdateCoreState(CoreState.Failed, failureMessage);
            return new CoreStartFailure(CoreStartOutcome.TimedOut, failureMessage, ServiceErrorCode.OperationTimedOut);
        }
        catch (OperationCanceledException)
        {
            if (localCoreStarted && !_coreLifecycle.UsingServiceCore)
            {
                await StopUnreadyLocalCoreAsync().ConfigureAwait(false);
                // Program overrides may already have committed the OS proxy.
                // Cancelling startup must revoke it after stopping this core,
                // while keeping the caller's cancellation and saved preference.
                await RevokeSystemProxyForCoreLossSafelyAsync(operationLease).ConfigureAwait(false);
            }

            if (Snapshot.Core.State is CoreState.Validating or CoreState.Starting)
            {
                UpdateCoreState(CoreState.Failed, "Mihomo 核心启动已取消，运行结果未确认。");
            }

            throw;
        }
        catch (Exception exception)
        {
            if (localCoreStarted && !_coreLifecycle.UsingServiceCore)
            {
                await StopUnreadyLocalCoreAsync().ConfigureAwait(false);
            }

            await RevokeSystemProxyForCoreLossSafelyAsync(operationLease);
            UpdateCoreState(CoreState.Failed, ErrorSanitizer.Sanitize(exception));
            if (_coreLifecycle.AwaitingServiceStart)
            {
                StartPolling();
            }
            return CoreStartFailure.FromException(exception);
        }
    }

    private async Task StopUnreadyLocalCoreAsync()
    {
        SetController(null);
        SetRuntimeBinding(null);
        try
        {
            if (_processManager.State is not CoreState.Stopped)
            {
                await _processManager.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException)
        {
            _logs.AddApplicationLog(new LogEntry(
                DateTimeOffset.UtcNow,
                "ClashTray",
                "error",
                $"启动失败后的本地核心清理未确认：{ErrorSanitizer.Sanitize(exception)}"));
        }
    }

    public Task StopCoreAsync(CancellationToken cancellationToken = default) =>
        AdmitCoreLifecycleAsync(
            "核心",
            (operationLease, token) => StopCoreCoreAsync(operationLease, token),
            cancellationToken);

    private async Task StopCoreCoreAsync(
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        try
        {
            _coreLifecycle.BeginTransition();
            UpdateCoreState(CoreState.Stopping, null);
            InvalidateCoreHealth();
            SetController(null);
            await _logs.StopLogStreamAsync();
            if (_coreLifecycle.UsingServiceCore)
            {
                try
                {
                    ServiceResponse response = await _localDevice.StopCoreAsync(cancellationToken);
                    if (!response.Succeeded)
                    {
                        _stateStore.Update(snapshot => snapshot with { Tun = AdoptServiceTunState(response.Tun) });
                        if (response.Core == CoreState.Stopped)
                        {
                            _coreLifecycle.DetachService();
                            SetRuntimeBinding(null);
                        }

                        if (response.Core == CoreState.Running)
                        {
                            SetController(CreateApiClient());
                        }

                        UpdateCoreState(response.Core, response.Error ?? "ClashTray 服务无法停止 Mihomo。");
                        throw new InvalidOperationException(
                            response.Error ?? "ClashTray 服务无法停止 Mihomo。");
                    }

                    _stateStore.Update(snapshot => snapshot with { Tun = AdoptServiceTunState(response.Tun) });
                }
                catch (TimeoutException exception)
                {
                    _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                    UpdateCoreState(CoreState.Failed, $"ClashTray 服务不可用，停止结果无法确认：{ErrorSanitizer.Sanitize(exception)}");
                    throw new InvalidOperationException(
                        "ClashTray 服务不可用，停止结果无法确认。",
                        exception);
                }
                catch (ServiceUnavailableException exception)
                {
                    _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                    UpdateCoreState(CoreState.Failed, $"ClashTray 服务不可用，停止结果无法确认：{ErrorSanitizer.Sanitize(exception)}");
                    throw new InvalidOperationException(
                        "ClashTray 服务不可用，停止结果无法确认。",
                        exception);
                }
                catch (UnauthorizedAccessException exception)
                {
                    _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                    UpdateCoreState(CoreState.Failed, $"ClashTray 服务访问被拒绝，停止结果无法确认：{ErrorSanitizer.Sanitize(exception)}");
                    throw new InvalidOperationException(
                        "ClashTray 服务访问被拒绝，停止结果无法确认。",
                        exception);
                }
                catch (ServiceRequestUnknownException exception)
                {
                    _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                    UpdateCoreState(CoreState.Failed, $"ClashTray 服务停止结果无法确认，请检查服务状态后重试：{ErrorSanitizer.Sanitize(exception)}");
                    throw new InvalidOperationException(
                        "ClashTray 服务停止结果无法确认，请检查服务状态后重试。",
                        exception);
                }
                catch (IOException exception)
                {
                    _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                    UpdateCoreState(CoreState.Failed, $"ClashTray 服务通信失败，停止结果无法确认：{ErrorSanitizer.Sanitize(exception)}");
                    throw new InvalidOperationException(
                        "ClashTray 服务通信失败，停止结果无法确认。",
                        exception);
                }

                _coreLifecycle.DetachService();
                SetRuntimeBinding(null);
            }
            else
            {
                await _processManager.StopAsync(cancellationToken);
                SetRuntimeBinding(null);
                _confirmedTunState = TunState.Off;
                _stateStore.Update(snapshot => snapshot with { Tun = TunState.Off });
            }

            UpdateCoreState(CoreState.Stopped, null);
        }
        finally
        {
            await RevokeSystemProxyForCoreLossSafelyAsync(operationLease);
        }
    }

    public Task RestartCoreAsync(CancellationToken cancellationToken = default) =>
        AdmitCoreLifecycleAsync(
            "核心",
            RestartCoreCoreAsync,
            cancellationToken);

    private async Task RestartCoreCoreAsync(
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        UpdateCoreState(CoreState.Restarting, null);
        await StopCoreCoreAsync(operationLease, cancellationToken);
        await StartCoreCoreAsync(operationLease, cancellationToken);
    }
}
