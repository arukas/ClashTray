using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    private bool IsCoreHealthy() =>
        Snapshot.Core.State == CoreState.Running && CoreHealthConfirmed;

    private const string SystemProxyListenerUnavailableMessage =
        "当前 Mixed TCP 监听未确认覆盖 127.0.0.1；系统代理保持关闭。请检查配置的 bind-address。";

    private bool TryGetConfirmedMixedPort(out int port)
    {
        CoreRuntimeBinding? binding = ActiveRuntimeBinding;
        if (Snapshot.Core.State == CoreState.Running
            && CoreHealthConfirmed
            && binding is { MixedReady: true, MixedPort: >= 1 and <= 65535, ListenerBindings.Count: >= 1 and <= 256 }
            && binding.ListenerBindings.Any(listener =>
                string.Equals(listener.Name, "mixed-tcp", StringComparison.Ordinal)
                && listener.Port == binding.MixedPort
                && listener.Transport == RuntimeListenerTransport.Tcp
                && IPAddress.TryParse(listener.Address, out IPAddress? address)
                && (listener.DualMode
                    ? address.Equals(IPAddress.IPv6Any)
                    : address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.Any))))
        {
            port = binding.MixedPort;
            return true;
        }

        port = 0;
        return false;
    }

    public Task RefreshDataAsync(CancellationToken cancellationToken = default) =>
        RefreshDataWithDemandAsync(ControllerDataDemand.All, cancellationToken);

    public bool SetPanelRefreshContext(bool visible, ControllerPanelPage page) =>
        _panelRefresh.Set(visible, page);

    public Task RefreshPanelDataAsync(CancellationToken cancellationToken = default) =>
        RefreshDataWithDemandAsync(_panelRefresh.GetImmediateDemand(), cancellationToken);

    private async Task RefreshDataWithDemandAsync(
        ControllerDataDemand demand,
        CancellationToken cancellationToken)
    {
        EndpointSession? remoteSession = _remoteRefresh.CaptureActiveRemoteSession(
            EndpointCommand.ObserveStatus,
            "刷新远程端点数据期间会话已切换，请重试。");
        if (remoteSession is not null)
        {
            EndpointSessionStatusEventArgs remoteStatus = _endpointSessions.Status;
            if (!await _remoteRefresh.RefreshSnapshotAsync(
                    remoteSession,
                    remoteStatus,
                    cancellationToken,
                    demand)
                .ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "远程端点数据刷新结果无法确认，请重试。");
            }

            return;
        }

        if (_api is not null)
        {
            await RefreshFromApiWithRetryAsync(cancellationToken, demand);
        }
    }

    private async Task RefreshFromApiAsync(
        CancellationToken cancellationToken,
        bool includeRulesAndProviders = true,
        ControllerDataDemand? demand = null)
    {
        MihomoApiClient? api = _api;
        if (api is null)
        {
            return;
        }

        bool coreHealthWasUnconfirmed = !CoreHealthConfirmed;
        await RefreshCoreHealthAsync(api, cancellationToken);
        await _dataRefresh.RefreshOptionalDataAsync(
            api,
            cancellationToken,
            includeRulesAndProviders || coreHealthWasUnconfirmed,
            coreHealthWasUnconfirmed ? ControllerDataDemand.All : demand);
    }

    private Task RefreshPollingDataAsync(CancellationToken cancellationToken) =>
        RefreshFromApiAsync(
            cancellationToken,
            includeRulesAndProviders: false,
            demand: _panelRefresh.GetPollingDemand(
                EndpointKind.Local,
                _endpointSessions.Status.Endpoint.Kind == EndpointKind.Local));

    private async Task RefreshCoreHealthAsync(MihomoApiClient api, CancellationToken cancellationToken)
    {
        long lifecycleEpoch = _coreLifecycle.Epoch;
        long processGeneration = _processManager.Generation;
        long controllerGeneration = ControllerGeneration;
        CoreRuntimeBinding binding = ActiveRuntimeBinding
            ?? throw new ManagedCoreOwnershipException();
        CoreHealthObservation observation = await _coreLifecycle.ObserveHealthAsync(api, binding, cancellationToken);
        string? versionText = observation.Version;
        ProxyMode? mode = observation.Mode;
        bool? tunEnabled = observation.TunEnabled;
        if (!ReferenceEquals(ActiveRuntimeBinding, binding)) { return; }
        TunState observedTun = ResolveConfirmedTunState(tunEnabled);
        bool committed = _stateStore.TryUpdate(
            snapshot => snapshot.Core.State == CoreState.Running
                && IsCurrentCoreBinding(
                    api,
                    controllerGeneration,
                    lifecycleEpoch,
                    processGeneration),
            snapshot => snapshot with
            {
                Core = snapshot.Core with
                {
                    State = CoreState.Running,
                    Version = versionText ?? snapshot.Core.Version,
                    Mode = mode ?? snapshot.Core.Mode,
                    ErrorMessage = null
                },
                Logs = _logs.Snapshot(),
                Tun = observedTun,
                ErrorMessage = null
            },
            out _);
        if (!committed)
        {
            return;
        }

        ConfirmCoreHealth(lifecycleEpoch, processGeneration, controllerGeneration, binding);
        if (!CoreHealthConfirmed)
        {
            return;
        }

        Publish();
        _logs.EnsureLogStreamStarted();
    }

    private TunState ResolveConfirmedTunState(bool? controllerEnabled)
    {
        if (controllerEnabled is false)
        {
            return _confirmedTunState is TunState.Off or TunState.Unavailable
                ? _confirmedTunState
                : TunState.Unknown;
        }

        // The service is the only writer. A controller boolean by itself is
        // deliberately represented as Unknown until the service has also
        // confirmed the Windows network probe for the same process.
        if (controllerEnabled is true && _confirmedTunState == TunState.On)
        {
            return TunState.On;
        }

        return _confirmedTunState == TunState.Unavailable
            ? TunState.Unavailable
            : TunState.Unknown;
    }

    private TunState AdoptServiceTunState(TunState state)
    {
        _confirmedTunState = state switch
        {
            TunState.On => TunState.On,
            TunState.Off => TunState.Off,
            _ => state
        };
        return state;
    }

    private async Task RefreshFromApiWithRetryAsync(
        CancellationToken cancellationToken,
        ControllerDataDemand demand = ControllerDataDemand.All)
    {
        await RefreshCoreHealthWithRetryAsync(cancellationToken);
        await ApplyProgramOverridesWithLeaseAsync(coreRunning: true, cancellationToken);
        MihomoApiClient? api = _api;
        if (api is not null)
        {
            await _dataRefresh.RefreshOptionalDataAsync(api, cancellationToken, demand: demand);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The retry loop classifies every non-cancellation failure as retryable until the attempt budget is exhausted.")]
    private async Task RefreshCoreHealthWithRetryAsync(CancellationToken cancellationToken)
    {
        MihomoApiClient? api = _api;
        if (api is null)
        {
            return;
        }

        Exception? lastException = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                await RefreshCoreHealthAsync(api, cancellationToken);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (attempt < 4)
            {
                lastException = exception;
                LogControllerFailure("核心健康检查", "/version 或 /configs", exception, attempt + 1, stopwatch.Elapsed);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt)), cancellationToken);
            }
            catch (Exception exception)
            {
                lastException = exception;
                LogControllerFailure("核心健康检查", "/version 或 /configs", exception, attempt + 1, stopwatch.Elapsed);
            }
        }

        throw lastException ?? new HttpRequestException("Mihomo 控制器暂未就绪。");
    }

    private void StartOptionalRefreshInBackground(MihomoApiClient? api)
    {
        if (api is null || _dataRefreshTask is { IsCompleted: false })
        {
            return;
        }

        _dataRefreshTask = Task.Run(
            () => RunOptionalRefreshAsync(token => _dataRefresh.RefreshOptionalDataAsync(api, token)),
            CancellationToken.None);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional data refresh is non-fatal; failures only leave the affected snapshot section stale.")]
    internal async Task RunOptionalRefreshAsync(Func<CancellationToken, Task> refresh)
    {
        try
        {
            await refresh(_runtimeCts.Token);
        }
        catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogControllerFailure("后台数据刷新", "/metrics", exception, 0);
            _stateStore.Update(snapshot => snapshot with { Logs = _logs.Snapshot() });
            Publish();
        }
    }

    private void SetCoreRunningPendingHealth(TunState tunState)
    {
        if (_coreLifecycle.AwaitingServiceStart)
        {
            _coreLifecycle.AttachService();
        }
        InvalidateCoreHealth();
        TunState observedTun = AdoptServiceTunState(tunState);
        _stateStore.Update(snapshot => snapshot with
        {
            Core = snapshot.Core with
            {
                State = CoreState.Running,
                ErrorMessage = null,
                TrafficAvailable = false,
                MemoryAvailable = false
            },
            Tun = observedTun,
            ErrorMessage = null
        });
        Publish();
    }

    private void MarkCoreHealthUnconfirmed(string phase, Exception exception, int retryCount = 0)
    {
        InvalidateCoreHealth();
        string message = $"核心状态暂时无法确认（{phase}：{DescribeControllerError(exception)}）。";
        LogControllerFailure(phase, "/version 或 /configs", exception, retryCount);
        _stateStore.Update(snapshot => snapshot with
        {
            Core = snapshot.Core with { State = CoreState.Running, ErrorMessage = message },
            ErrorMessage = message,
            Logs = _logs.Snapshot()
        });
        Publish();
    }

    private void LogControllerFailure(
        string phase,
        string path,
        Exception exception,
        int retryCount,
        TimeSpan? elapsed = null)
    {
        string status = exception is HttpRequestException { StatusCode: { } statusCode }
            ? $"HTTP {(int)statusCode}"
            : "HTTP 未确认";
        string duration = elapsed is null ? "未测量" : $"{elapsed.Value.TotalMilliseconds:0}ms";
        string hosting = _coreLifecycle.UsingServiceCore ? "service" : "local";
        string message = $"{phase}失败：托管方式={hosting}，路径={path}，{status}，耗时={duration}，重试={retryCount}，错误类型={DescribeControllerError(exception)}。";
        _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "warning", message));
    }

    private static string DescribeControllerError(Exception exception) => exception switch
    {
        ServiceCommandException { ErrorCode: ServiceErrorCode.RuntimeBindingMetadataMissing or ServiceErrorCode.RuntimeBindingInvalid } bindingError
            => ErrorSanitizer.Sanitize(bindingError.Message),
        ManagedCoreOwnershipException ownershipError => ErrorSanitizer.Sanitize(ownershipError.Message),
        HttpRequestException { StatusCode: { } statusCode } => $"HTTP {(int)statusCode}",
        MihomoStreamException streamException => $"{streamException.Path} {streamException.Kind}",
        TimeoutException => "首条记录超时",
        OperationCanceledException => "已取消",
        _ => exception.GetType().Name
    };

    private void OnProcessStateChanged(object? sender, CoreState state)
    {
        bool unexpectedCoreLost = state == CoreState.Failed
            && Snapshot.Core.State is CoreState.Running or CoreState.Starting
            && !_runtimeCts.IsCancellationRequested;
        if (unexpectedCoreLost)
        {
            // Invalidate the controller binding before publishing CoreLost. Any
            // health response already in flight now fails the generation check.
            SetController(null);
            SetRuntimeBinding(null);
        }

        UpdateCoreState(
            state,
            state == CoreState.Failed ? "Mihomo 进程已退出" : null,
            unexpectedCoreLost);
    }

    private void UpdateCoreState(CoreState state, string? error, bool unexpectedCoreLost = false)
    {
        if (state != CoreState.Running)
        {
            InvalidateCoreHealth();
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "error", error));
        }

        _stateStore.Update(snapshot => snapshot with
        {
            Core = snapshot.Core with { State = state, ErrorMessage = error },
            ErrorMessage = error,
            Logs = _logs.Snapshot()
        });
        Publish();
        if (unexpectedCoreLost)
        {
            QueueSystemProxyRecovery(new CoreLossContext(
                _coreLifecycle.Epoch,
                _processManager.Generation,
                ControllerGeneration,
                Volatile.Read(ref _proxyOwnershipRevision),
                Volatile.Read(ref _proxyIntentRevision),
                CoreHealthConfirmed));
        }
    }

    private bool CoreHealthConfirmed => _coreLifecycle.IsHealthConfirmed(ControllerGeneration, _controllerSessions.Current is not null);

    private void ConfirmCoreHealth(long lifecycleEpoch, long processGeneration, long controllerGeneration, CoreRuntimeBinding? observedBinding = null) =>
        _coreLifecycle.ConfirmHealth(lifecycleEpoch, processGeneration, controllerGeneration, observedBinding ?? ActiveRuntimeBinding);

    private void InvalidateCoreHealth() => _coreLifecycle.InvalidateHealth();
}
