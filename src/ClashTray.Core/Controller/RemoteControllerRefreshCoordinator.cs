using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal abstract record MutationRefreshScope
{
    private sealed record FullSnapshot : MutationRefreshScope;
    internal static MutationRefreshScope Full { get; } = new FullSnapshot();
}

/// <summary>
/// Owns the remote-endpoint controller pipeline: refresh lifecycle, snapshot
/// data cache, live log stream, and mutation follow-up refreshes for the
/// currently selected remote session. All state transitions are keyed by the
/// session manager's generation and selection revision, so work belonging to
/// a replaced session is discarded instead of racing the new one. The local
/// (service-owned) core pipeline stays in <see cref="ClashTrayRuntime"/>.
/// </summary>
internal sealed class RemoteControllerRefreshCoordinator : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

    private readonly EndpointSessionManager _sessions;
    private readonly CancellationToken _runtimeCancellation;
    private readonly Func<string> _logLevelAccessor;
    private readonly Action _publishAppSnapshot;
    private readonly Action _queueThrottledPublish;
    private readonly Action<string, string, Exception, int> _logControllerFailure;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<EndpointSession, EndpointSessionStatusEventArgs, CancellationToken, Task> _logStreamRunner;
    private readonly Func<ControllerDataDemand> _pollingDemand;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private BoundedLogBuffer _logBuffer = BoundedLogBuffer.WithInitialHistory(500);
    private CancellationTokenSource? _refreshCts;
    private Task? _refreshTask;
    private RemoteControllerData? _controllerData;
    private RemoteRefreshCompletion? _refreshCompletion;
    private EndpointSessionStatusEventArgs? _handledStatus;

    public RemoteControllerRefreshCoordinator(
        EndpointSessionManager sessions,
        Func<string> logLevelAccessor,
        Action publishAppSnapshot,
        Action queueThrottledPublish,
        Action<string, string, Exception, int> logControllerFailure,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        Func<EndpointSession, EndpointSessionStatusEventArgs, CancellationToken, Task>? logStreamRunner,
        CancellationToken runtimeCancellation,
        Func<ControllerDataDemand>? pollingDemand = null)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(logLevelAccessor);
        ArgumentNullException.ThrowIfNull(publishAppSnapshot);
        ArgumentNullException.ThrowIfNull(queueThrottledPublish);
        ArgumentNullException.ThrowIfNull(logControllerFailure);
        _sessions = sessions;
        _runtimeCancellation = runtimeCancellation;
        _logLevelAccessor = logLevelAccessor;
        _publishAppSnapshot = publishAppSnapshot;
        _queueThrottledPublish = queueThrottledPublish;
        _logControllerFailure = logControllerFailure;
        _delayAsync = delayAsync ?? Task.Delay;
        _logStreamRunner = logStreamRunner ?? RunRemoteLogStreamAsync;
        _pollingDemand = pollingDemand ?? (() => ControllerDataDemand.All);
    }

    internal void HandleSessionStatusChanged(object? sender, EndpointSessionStatusEventArgs status) =>
        ApplySessionStatus(status);

    private Task? ApplySessionStatus(EndpointSessionStatusEventArgs status)
    {
        Task? firstRefresh;
        lock (_gate)
        {
            if (_runtimeCancellation.IsCancellationRequested || !ReferenceEquals(status, _sessions.Status)) { return null; }
            if (ReferenceEquals(status, _handledStatus)) { return _refreshCompletion?.Completion.Task; }

            _handledStatus = status;
            _controllerData = null;
            _logBuffer = BoundedLogBuffer.WithInitialHistory(500);
            _refreshCompletion?.Completion.TrySetCanceled();
            _refreshCompletion = status.State == EndpointSessionState.Connected
                ? new RemoteRefreshCompletion(status.Generation, status.SelectionRevision,
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
                : null;
            firstRefresh = _refreshCompletion?.Completion.Task;
        }

        _ = RestartRefreshAsync(status);
        _publishAppSnapshot();
        return firstRefresh;
    }

    internal ControllerSessionSnapshot? BuildActiveControllerSnapshot(EndpointSessionStatusEventArgs status, EndpointSession? session)
    {
        if (status.Endpoint.Kind != EndpointKind.Remote)
        {
            return null;
        }

        ControllerSessionSnapshot snapshot = EndpointSessionSnapshotFactory.Create(
            status.Endpoint,
            status,
            session?.Handshake);
        MihomoControllerSnapshotData? remoteData = null;
        lock (_gate)
        {
            if (_controllerData is { } currentData
                && currentData.Generation == status.Generation
                && currentData.SelectionRevision == status.SelectionRevision)
            {
                IReadOnlyList<LogEntry> logs = _logBuffer.Snapshot();
                remoteData = ReferenceEquals(currentData.Snapshot.Logs, logs)
                    ? currentData.Snapshot
                    : currentData.Snapshot with { Logs = logs };
                _controllerData = currentData with { Snapshot = remoteData };
            }
        }

        if (remoteData is null)
        {
            return snapshot.State == EndpointSessionState.Connected
                ? snapshot with { State = EndpointSessionState.Connecting }
                : snapshot;
        }

        return snapshot with
        {
            State = remoteData.ErrorMessage is null
                ? snapshot.State
                : snapshot.State == EndpointSessionState.Connected
                    ? EndpointSessionState.Reconnecting
                    : snapshot.State,
            LastConfirmedAt = remoteData.LastConfirmedAt ?? snapshot.LastConfirmedAt,
            Status = remoteData.Status,
            ProxyGroups = remoteData.ProxyGroups,
            ProxyNodes = remoteData.ProxyNodes,
            Connections = remoteData.Connections,
            Rules = remoteData.Rules,
            ConnectionsSummary = remoteData.ConnectionsSummary,
            RulesSummary = remoteData.RulesSummary,
            Providers = remoteData.Providers,
            RuleProviders = remoteData.RuleProviders,
            Logs = remoteData.Logs,
            ErrorMessage = remoteData.ErrorMessage ?? snapshot.ErrorMessage,
            ErrorCode = remoteData.ErrorMessage is null
                ? snapshot.ErrorCode
                : ErrorCode.EndpointStaleResult
        };
    }

    internal EndpointSession? CaptureActiveRemoteSession(
        EndpointCommand command,
        string staleSessionMessage)
    {
        EndpointSessionStatusEventArgs status = _sessions.Status;
        if (status.Endpoint.Kind != EndpointKind.Remote)
        {
            return null;
        }

        EndpointSession? session = _sessions.Current;
        if (session is null || !IsCurrentRemoteSession(session, status))
        {
            throw new InvalidOperationException(staleSessionMessage);
        }

        EndpointCommandPolicy.EnsureAllowed(session.Endpoint.Kind, session.Capabilities, command);
        if ((EndpointCommandPolicy.GetRequiredCapability(command) & EndpointCapabilityDefaults.ControllerOperations) != 0)
        {
            lock (_gate)
            {
                if (!HasConfirmedSnapshot(session))
                {
                    throw new InvalidOperationException("远程 Controller 数据尚未确认，请等待刷新完成。");
                }
            }
        }
        return session;
    }

    private bool HasConfirmedSnapshot(EndpointSession session) =>
        _controllerData is { Snapshot.ErrorMessage: null } data
        && data.Generation == session.Generation
        && data.SelectionRevision == session.SelectionRevision;

    internal void ClearLogs(EndpointCommandTarget target)
    {
        lock (_gate)
        {
            EndpointSession? session = _sessions.Current;
            if (session is null || session.Endpoint.Id != target.EndpointId || session.Generation != target.Generation
                || !IsCurrentRemoteSession(session, _sessions.Status) || !HasConfirmedSnapshot(session))
            {
                return;
            }
            _logBuffer.Clear();
        }
        _publishAppSnapshot();
    }

    internal bool IsCurrentRemoteSession(
        EndpointSession session,
        EndpointSessionStatusEventArgs status)
    {
        (EndpointSessionStatusEventArgs currentStatus, EndpointSession? current) = _sessions.CaptureSelection();
        return ReferenceEquals(current, session)
            && current.Generation == status.Generation
            && current.SelectionRevision == status.SelectionRevision
            && currentStatus.Endpoint.Id == status.Endpoint.Id
            && currentStatus.Generation == status.Generation
            && currentStatus.SelectionRevision == status.SelectionRevision
            && currentStatus.State == EndpointSessionState.Connected;
    }

    internal async Task<bool> WaitForRefreshAsync(EndpointSession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (EndpointSessionStatusEventArgs status, EndpointSession? current) = _sessions.CaptureSelection();
        if (!ReferenceEquals(current, session)) { return false; }

        // The status notification may still be queued behind a page callback.
        Task? completion = ApplySessionStatus(status);
        if (completion is null) { return false; }
        try { await completion.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        return ReferenceEquals(session, _sessions.Current);
    }

    internal async Task<bool> RefreshSnapshotAsync(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        CancellationToken cancellationToken,
        ControllerDataDemand demand = ControllerDataDemand.All,
        bool retryFailedResources = false)
    {
        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MihomoControllerSnapshotData? previousData = null;
            lock (_gate)
            {
                if (_controllerData is { } currentData
                    && currentData.Generation == status.Generation
                    && currentData.SelectionRevision == status.SelectionRevision)
                {
                    previousData = currentData.Snapshot;
                }
            }

            if (previousData is null) { demand = ControllerDataDemand.All; }
            else if (retryFailedResources) { demand |= previousData.FailedDemand; }

            MihomoControllerSnapshotData snapshot = await MihomoControllerSnapshotReader.ReadWithDemandAsync(
                    session.Api,
                    session.Handshake.Version,
                    $"mihomo/{status.Endpoint.DisplayName}",
                    previousData,
                    includeLogs: false,
                    demand,
                    cancellationToken)
                .ConfigureAwait(false);

            lock (_gate)
            {
                if (!IsCurrentRemoteSession(session, status)) { return false; }
                snapshot = snapshot with { Logs = _logBuffer.Snapshot() };
                _controllerData = new RemoteControllerData(
                    status.Generation,
                    status.SelectionRevision,
                    snapshot);
                CompleteRefreshUnsafe(
                    status.Generation,
                    status.SelectionRevision,
                    succeeded: true);
            }

            _publishAppSnapshot();
            return true;
        }
        finally
        {
            _readLock.Release();
        }
    }

    internal async Task<bool> RefreshMutationSnapshotAsync(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        MutationRefreshScope refreshScope,
        CancellationToken cancellationToken)
    {
        if (refreshScope == MutationRefreshScope.Full)
        {
            return await RefreshSnapshotAsync(session, status, cancellationToken)
                .ConfigureAwait(false);
        }

        await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MihomoControllerSnapshotData snapshot;
            lock (_gate)
            {
                snapshot = _controllerData is { } current
                    && current.Generation == status.Generation
                    && current.SelectionRevision == status.SelectionRevision
                    ? current.Snapshot
                    : CreateRemoteSnapshotBaseline(session);
            }

            if (refreshScope is ModeIntent)
            {
                using JsonDocument configuration = await session.Api.GetConfigurationAsync(
                    force: false,
                    cancellationToken);
                ProxyMode mode = MihomoDataParser.RequireMode(configuration);
                snapshot = snapshot with { Status = snapshot.Status with { Mode = mode } };
            }
            else
            {
                using JsonDocument proxies = await session.Api.GetProxiesAsync(cancellationToken);
                (IReadOnlyList<ProxyGroup> groups, IReadOnlyList<ProxyNode> nodes) = MihomoDataParser.ParseProxies(proxies);
                snapshot = snapshot with
                {
                    ProxyGroups = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyGroups, groups, SnapshotDataComparer.ProxyGroupsEqual),
                    ProxyNodes = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyNodes, nodes, SnapshotDataComparer.ProxyNodesEqual)
                };
            }

            lock (_gate)
            {
                if (!IsCurrentRemoteSession(session, status)) { return false; }
                snapshot = snapshot with
                {
                    Logs = _logBuffer.Snapshot(),
                    LastConfirmedAt = snapshot.ErrorMessage is null ? DateTimeOffset.UtcNow : snapshot.LastConfirmedAt
                };
                _controllerData = new RemoteControllerData(
                    status.Generation,
                    status.SelectionRevision,
                    snapshot);
            }

            _publishAppSnapshot();
            return refreshScope switch
            {
                ModeIntent mode => snapshot.Status.Mode == mode.Mode,
                ProxySelectionIntent selection => selection.IsConfirmedBy(snapshot.ProxyGroups),
                _ => throw new InvalidOperationException("无法识别控制器操作。")
            };
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException
            or TimeoutException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            MarkControllerFailure(session, status, exception, refreshScope);
            _publishAppSnapshot();
            throw;
        }
        finally
        {
            _readLock.Release();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "Refresh task failure during shutdown is logged and must not escape the disposal path.")]
    internal async Task StopRefreshAsync()
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                _controllerData = null;
                _refreshCompletion?.Completion.TrySetCanceled();
                _refreshCompletion = null;
            }
            await ReleaseRefreshAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Dispose()
    {
        _refreshCts?.Dispose();
        _refreshCts = null;
        _lifecycleLock.Dispose();
        _readLock.Dispose();
        GC.SuppressFinalize(this);
    }

    // The lifecycle lock owns both the refresh task and its cancellation source.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "Observe and log refresh cleanup failures while releasing the previous session.")]
    private async Task ReleaseRefreshAsync()
    {
        CancellationTokenSource? cancellation = _refreshCts;
        Task? refresh = _refreshTask;
        _refreshCts = null;
        _refreshTask = null;
        try
        {
            if (cancellation is not null) { await cancellation.CancelAsync().ConfigureAwait(false); }
        }
        catch (Exception exception) { _logControllerFailure("远程 Controller 刷新取消", "/configs 或 /proxies", exception, 0); }
        try
        {
            if (refresh is not null) { await refresh.ConfigureAwait(false); }
        }
        catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true) { }
        catch (Exception exception) { _logControllerFailure("远程 Controller 刷新", "/configs 或 /proxies", exception, 0); }
        finally { cancellation?.Dispose(); }
    }

    private async Task RestartRefreshAsync(EndpointSessionStatusEventArgs requestedStatus)
    {
        try
        {
            await _lifecycleLock.WaitAsync(_runtimeCancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_runtimeCancellation.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (!ReferenceEquals(_sessions.Status, requestedStatus)) { return; }
            await ReleaseRefreshAsync().ConfigureAwait(false);
            (EndpointSessionStatusEventArgs status, EndpointSession? session) = _sessions.CaptureSelection();
            if (session is null || !ReferenceEquals(status, requestedStatus) || status.State != EndpointSessionState.Connected)
            {
                return;
            }

            _refreshCts = CancellationTokenSource.CreateLinkedTokenSource(_runtimeCancellation);
            _refreshTask = RunRefreshLoopAsync(session, status, _refreshCts);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "The refresh loop keeps remote session data alive across arbitrary failures: each failure is logged, surfaced in the snapshot, and retried with backoff.")]
    private async Task RunRefreshLoopAsync(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        CancellationTokenSource refreshCts)
    {
        // Publish the task under the lifecycle lock before any callback can request another refresh.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        bool initialRefreshPending = true;
        bool remoteLogStreamStarted = false;
        Task? remoteLogStreamTask = null;
        TimeSpan retryDelay = RetryDelay;
        try
        {
            while (true)
            {
                refreshCts.Token.ThrowIfCancellationRequested();
                try
                {
                    if (!await RefreshSnapshotAsync(
                            session,
                            status,
                            refreshCts.Token,
                            _pollingDemand(), retryFailedResources: true)
                        .ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!remoteLogStreamStarted)
                    {
                        remoteLogStreamStarted = true;
                        remoteLogStreamTask = Task.WhenAll(
                            _logStreamRunner(session, status, refreshCts.Token),
                            ReadInitialLogHistoryAsync(session, status, refreshCts.Token));
                    }

                    initialRefreshPending = false;
                    retryDelay = RetryDelay;
                    await _delayAsync(RefreshInterval, refreshCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (refreshCts.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    if (!IsCurrentRemoteSession(session, status))
                    {
                        return;
                    }

                    MarkControllerFailure(session, status, exception);

                    lock (_gate)
                    {
                        if (initialRefreshPending)
                        {
                            CompleteRefreshUnsafe(
                                status.Generation,
                                status.SelectionRevision,
                                succeeded: false);
                            initialRefreshPending = false;
                        }
                    }

                    _logControllerFailure("远程 Controller 刷新", "/configs 或 /proxies", exception, 0);
                    _publishAppSnapshot();
                    await _delayAsync(retryDelay, refreshCts.Token)
                        .ConfigureAwait(false);
                    retryDelay = TimeSpan.FromTicks(Math.Min(
                        MaxRetryDelay.Ticks,
                        retryDelay.Ticks * 2));
                }
            }
        }
        catch (OperationCanceledException) when (refreshCts.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsCurrentRemoteSession(session, status))
            {
                MarkControllerFailure(session, status, exception);
                lock (_gate)
                {
                    CompleteRefreshUnsafe(
                        status.Generation,
                        status.SelectionRevision,
                        succeeded: false);
                }
                _logControllerFailure("远程 Controller 刷新", "/configs 或 /proxies", exception, 0);
                _publishAppSnapshot();
            }
        }
        finally
        {
            if (remoteLogStreamTask is not null)
            {
                try
                {
                    await refreshCts.CancelAsync().ConfigureAwait(false);
                    await remoteLogStreamTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (refreshCts.IsCancellationRequested)
                {
                }
                catch (Exception exception)
                {
                    _logControllerFailure("远程 Mihomo 实时日志", "/logs", exception, 0);
                }
            }
        }
    }

    private void MarkControllerFailure(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        Exception exception,
        MutationRefreshScope? scope = null)
    {
        string detail = ErrorSanitizer.Sanitize(exception);
        string errorMessage = $"远程 Controller 部分数据刷新失败：{detail}";
        lock (_gate)
        {
            if (!IsCurrentRemoteSession(session, status)) { return; }
            MihomoControllerSnapshotData snapshot = _controllerData is { } currentData
                && currentData.Generation == status.Generation
                && currentData.SelectionRevision == status.SelectionRevision
                ? currentData.Snapshot
                : CreateRemoteSnapshotBaseline(session);
            if (scope is ModeIntent or ProxySelectionIntent)
            {
                bool proxySelection = scope is ProxySelectionIntent;
                Dictionary<string, string> errors = snapshot.ResourceErrors is { } previousErrors
                    ? new(previousErrors, StringComparer.Ordinal) : new(StringComparer.Ordinal);
                string resource = proxySelection ? MihomoControllerSnapshotData.ProxyResource : MihomoControllerSnapshotData.ConfigurationResource;
                errors[resource] = detail;
                snapshot = snapshot with
                {
                    ResourceErrors = errors,
                    FailedDemand = proxySelection ? snapshot.FailedDemand | ControllerDataDemand.Proxies : snapshot.FailedDemand
                };
            }
            else
            {
                snapshot = snapshot with { FailedDemand = ControllerDataDemand.All };
            }
            _controllerData = new RemoteControllerData(
                status.Generation,
                status.SelectionRevision,
                snapshot with
                {
                    Status = snapshot.Status with { ErrorMessage = errorMessage },
                    ErrorMessage = errorMessage
                });
        }
    }

    private void CompleteRefreshUnsafe(
        long generation,
        long selectionRevision,
        bool succeeded)
    {
        if (_refreshCompletion is { } completion
            && completion.Generation == generation
            && completion.SelectionRevision == selectionRevision)
        {
            completion.Completion.TrySetResult(succeeded);
        }
    }

    private static MihomoControllerSnapshotData CreateRemoteSnapshotBaseline(EndpointSession session)
    {
        CoreStatus status = MihomoControllerSnapshotData.InitialStatus(CoreState.Running, session.Handshake.Version);
        return new MihomoControllerSnapshotData(status, [], [], [], [], [], [], [], null, null);
    }

    private async Task RunRemoteLogStreamAsync(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        CancellationToken cancellationToken)
    {
        TimeSpan retryDelay = TimeSpan.FromSeconds(1);
        string path = $"/logs?level={Uri.EscapeDataString(_logLevelAccessor())}&format=structured";
        string logSource = $"mihomo/{status.Endpoint.DisplayName}";
        while (!cancellationToken.IsCancellationRequested
            && IsCurrentRemoteSession(session, status))
        {
            try
            {
                using ClientWebSocket socket = await session.ConnectWebSocketAsync(
                    path,
                    cancellationToken).ConfigureAwait(false);
                retryDelay = TimeSpan.FromSeconds(1);
                await ControllerLogStreamReceiver.ReceiveLogMessagesAsync(
                    socket,
                    logSource,
                    entry => AddRemoteLog(session, status, entry),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
            }
            catch (WebSocketException)
            {
            }
            catch (HttpRequestException)
            {
            }
            catch (IOException)
            {
            }
            catch (AuthenticationException)
            {
            }
            catch (CryptographicException)
            {
            }

            if (cancellationToken.IsCancellationRequested
                || !IsCurrentRemoteSession(session, status))
            {
                break;
            }

            _logControllerFailure(
                "远程 Mihomo 实时日志",
                "/logs",
                new IOException("远程日志 WebSocket 已断开。"),
                retryDelay == TimeSpan.FromSeconds(1) ? 0 : 1);
            _queueThrottledPublish();
            try
            {
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            retryDelay = TimeSpan.FromSeconds(Math.Min(30, retryDelay.TotalSeconds * 2));
        }
    }

    private async Task ReadInitialLogHistoryAsync(EndpointSession session, EndpointSessionStatusEventArgs status, CancellationToken cancellationToken)
    {
        // Some controllers return a finite history. Official Mihomo streams here and may be silent.
        ControllerResourceRead<IReadOnlyList<LogEntry>> history = await ControllerResourceSampler.ReadDocumentAsync(
            () => session.Api.GetLogsAsync(cancellationToken: cancellationToken),
            document => MihomoDataParser.ParseLogs(document, $"mihomo/{status.Endpoint.DisplayName}"),
            static () => (IReadOnlyList<LogEntry>)[], cancellationToken, ControllerReadCancellationPolicy.PropagateRequested).ConfigureAwait(false);
        if (!history.Succeeded || history.Value.Count == 0) { return; }
        lock (_gate)
        {
            if (!IsCurrentRemoteSession(session, status) || _controllerData?.Generation != status.Generation
                || _controllerData.SelectionRevision != status.SelectionRevision) { return; }
            _logBuffer.PrependInitialHistory(history.Value);
        }
        _publishAppSnapshot();
    }

    private void AddRemoteLog(
        EndpointSession session,
        EndpointSessionStatusEventArgs status,
        LogEntry entry)
    {
        lock (_gate)
        {
            if (!IsCurrentRemoteSession(session, status)
                || _controllerData is not { } currentData
                || currentData.Generation != status.Generation
                || currentData.SelectionRevision != status.SelectionRevision)
            {
                return;
            }

            _logBuffer.Add(entry);
        }

        _queueThrottledPublish();
    }

    private sealed record RemoteControllerData(
        long Generation,
        long SelectionRevision,
        MihomoControllerSnapshotData Snapshot);

    private sealed record RemoteRefreshCompletion(
        long Generation,
        long SelectionRevision,
        TaskCompletionSource<bool> Completion);
}
