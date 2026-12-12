using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record ModeIntent(ProxyMode Mode, bool RouteToRemote, EndpointCommandTarget Target) : MutationRefreshScope;

internal sealed record ProxySelectionIntent(string Group, string Proxy, EndpointCommandTarget Target) : MutationRefreshScope
{
    internal bool IsConfirmedBy(IReadOnlyList<ProxyGroup> groups) =>
        groups.Any(item => item.Name == Group && item.Current == Proxy);
}

/// <summary>
/// Executes one controller mutation against the active local or remote
/// endpoint and lands the confirmed follow-up refresh. Implemented by
/// <see cref="ClashTrayRuntime"/> because the refresh path still owns the
/// shared data lock and polling pipeline.
/// </summary>
internal delegate Task ControllerMutationExecutor(
    EndpointCommand command,
    string staleSessionMessage,
    string remoteRefreshFailureMessage,
    Func<MihomoApiClient, CancellationToken, Task> execute,
    EndpointCommandTarget expectedTarget,
    MutationRefreshScope refreshScope,
    CancellationToken cancellationToken);
/// <summary>
/// Owns the user-facing proxy operations: mode switching, node selection, and
/// latency testing. Mode and selection intents are coalesced latest-wins,
/// delay tests are single-flight per node/group, and every mutation runs on
/// the shared lane of the runtime operation gate. The intent tables are
/// bounded so attacker-controlled remote group names cannot grow them without
/// limit.
/// </summary>
internal sealed class ProxyOperationCoordinator
{
    private static readonly Uri DelayTestUri = new("https://www.gstatic.com/generate_204");

    private readonly OperationGate _operationGate;
    private readonly RuntimeStateStore _stateStore;
    private readonly EndpointSessionManager _endpointSessions;
    private readonly RemoteControllerRefreshCoordinator _remoteRefresh;
    private readonly RuntimeLogCoordinator _logs;
    private readonly ControllerSessionGuard _controllerGuard;
    private readonly Func<AppSettings> _settingsAccessor;
    private readonly ControllerMutationExecutor _mutationExecutor;
    private readonly Func<MihomoApiClient, long, IReadOnlyDictionary<string, int?>, CancellationToken, Task> _groupDelayCommitter;
    private readonly Action _publish;
    private readonly CancellationToken _runtimeCancellation;
    private readonly Func<EndpointCommandTarget> _captureActiveTarget;
    private readonly Func<EndpointCommandTarget> _captureLocalTarget;
    private readonly LatestWinsOperation<ModeIntent> _modeOperation = new("模式");
    private readonly object _proxyOperationGate = new();
    private readonly Dictionary<string, LatestWinsOperation<ProxySelectionIntent>> _proxyOperations =
        new(StringComparer.Ordinal);
    private readonly object _delayOperationGate = new();
    private readonly record struct DelayKey(EndpointCommandTarget Target, string Name);
    private readonly Dictionary<DelayKey, SingleFlightOperation<int?>> _proxyDelayOperations = [];
    private readonly Dictionary<DelayKey, SingleFlightOperation<IReadOnlyDictionary<string, int?>>> _proxyGroupDelayOperations = [];

    public ProxyOperationCoordinator(
        OperationGate operationGate,
        RuntimeStateStore stateStore,
        EndpointSessionManager endpointSessions,
        RemoteControllerRefreshCoordinator remoteRefresh,
        RuntimeLogCoordinator logs,
        ControllerSessionGuard controllerGuard,
        Func<AppSettings> settingsAccessor,
        ControllerMutationExecutor mutationExecutor,
        Func<MihomoApiClient, long, IReadOnlyDictionary<string, int?>, CancellationToken, Task> groupDelayCommitter,
        Action publish,
        CancellationToken runtimeCancellation,
        Func<EndpointCommandTarget>? captureActiveTarget = null,
        Func<EndpointCommandTarget>? captureLocalTarget = null)
    {
        ArgumentNullException.ThrowIfNull(operationGate);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(endpointSessions);
        ArgumentNullException.ThrowIfNull(remoteRefresh);
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(controllerGuard);
        ArgumentNullException.ThrowIfNull(settingsAccessor);
        ArgumentNullException.ThrowIfNull(mutationExecutor);
        ArgumentNullException.ThrowIfNull(groupDelayCommitter);
        ArgumentNullException.ThrowIfNull(publish);
        _operationGate = operationGate;
        _stateStore = stateStore;
        _endpointSessions = endpointSessions;
        _remoteRefresh = remoteRefresh;
        _logs = logs;
        _controllerGuard = controllerGuard;
        _settingsAccessor = settingsAccessor;
        _mutationExecutor = mutationExecutor;
        _groupDelayCommitter = groupDelayCommitter;
        _publish = publish;
        _runtimeCancellation = runtimeCancellation;
        _captureActiveTarget = captureActiveTarget
            ?? (() => new EndpointCommandTarget(EndpointId.Local, 0));
        _captureLocalTarget = captureLocalTarget
            ?? (() => new EndpointCommandTarget(EndpointId.Local, 0));
    }

    public async Task SetModeAsync(
        ProxyMode mode,
        EndpointCommandTarget? expectedTarget = null,
        CancellationToken cancellationToken = default)
    {
        EndpointCommandTarget target = expectedTarget ?? _captureActiveTarget();
        await _modeOperation.RequestAsync(
                new ModeIntent(mode, RouteToRemote: true, target),
                (intent, token) => SetModeIntentCoreAsync(
                    intent,
                    token),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SetLocalModeAsync(
        ProxyMode mode,
        EndpointCommandTarget? expectedTarget = null,
        CancellationToken cancellationToken = default)
    {
        EndpointCommandTarget target = expectedTarget ?? _captureLocalTarget();
        await _modeOperation.RequestAsync(
                new ModeIntent(mode, RouteToRemote: false, target),
                (intent, token) => SetModeIntentCoreAsync(
                    intent,
                    token),
                cancellationToken)
            .ConfigureAwait(false);
    }
    private async Task<ModeIntent> SetModeIntentCoreAsync(
        ModeIntent intent,
        CancellationToken cancellationToken)
    {
        using (OperationGate.Lease operationLease = await _operationGate.AcquireSharedAsync(cancellationToken))
        {
            await _mutationExecutor(
                EndpointCommand.SwitchMode,
                "模式切换期间核心会话已切换，请重试。",
                "远程端点模式切换结果无法确认，请重试。",
                (api, token) => MihomoApiClient.DisposeResponseAsync(api.SetModeAsync(intent.Mode, token)),
                intent.Target,
                refreshScope: intent,
                cancellationToken: cancellationToken);
        }

        return intent;
    }

    public Task SelectProxyAsync(
        string group,
        string proxy,
        EndpointCommandTarget? expectedTarget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        ArgumentException.ThrowIfNullOrWhiteSpace(proxy);
        EndpointCommandTarget target = expectedTarget ?? _captureActiveTarget();
        LatestWinsOperation<ProxySelectionIntent> operation = GetProxySelectionOperation(group);
        ProxySelectionIntent intent = new(group, proxy, target);
        return SelectProxyLatestAsync(operation, intent, cancellationToken);
    }
    private LatestWinsOperation<ProxySelectionIntent> GetProxySelectionOperation(string group)
    {
        lock (_proxyOperationGate)
        {
            if (!_proxyOperations.TryGetValue(group, out LatestWinsOperation<ProxySelectionIntent>? operation))
            {
                // Keep the intent table bounded even if a remote endpoint
                // returns attacker-controlled group names over time.
                if (!TrimIdleOperations(_proxyOperations, static operation => operation.IsBusy))
                {
                    throw new OperationBusyException("节点");
                }

                operation = new LatestWinsOperation<ProxySelectionIntent>("节点");
                _proxyOperations[group] = operation;
            }

            return operation;
        }
    }

    private async Task SelectProxyLatestAsync(
        LatestWinsOperation<ProxySelectionIntent> operation,
        ProxySelectionIntent intent,
        CancellationToken cancellationToken)
    {
        await operation.RequestAsync(
                intent,
                (requested, token) => SelectProxyIntentCoreAsync(requested, token),
                cancellationToken)
            .ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "A failed optional connection cleanup is reported as partial success after the node selection has been confirmed.")]
    private async Task<ProxySelectionIntent> SelectProxyIntentCoreAsync(
        ProxySelectionIntent intent,
        CancellationToken cancellationToken)
    {
        using (OperationGate.Lease operationLease = await _operationGate.AcquireSharedAsync(cancellationToken))
        {
            string? previousProxy = _stateStore.Snapshot.ProxyGroups
                .FirstOrDefault(item => string.Equals(item.Name, intent.Group, StringComparison.Ordinal))
                ?.Current;
            MihomoApiClient? localApi = null;
            bool selectionChanged = previousProxy is not null
                && !string.Equals(previousProxy, intent.Proxy, StringComparison.Ordinal);

            await _mutationExecutor(
                EndpointCommand.SwitchProxy,
                "节点切换期间核心会话已切换，请重新选择节点。",
                "远程端点节点切换结果无法确认，请重试。",
                (api, token) =>
                {
                    if (intent.Target.EndpointId == EndpointId.Local) { localApi = api; }
                    return MihomoApiClient.DisposeResponseAsync(api.SelectProxyAsync(intent.Group, intent.Proxy, token));
                },
                intent.Target,
                refreshScope: intent,
                cancellationToken: cancellationToken);

            if (localApi is not null && selectionChanged && _settingsAccessor().DisconnectConnectionsAfterProxySwitch)
            {
                const string stale = "节点切换期间核心会话已切换，请重新选择节点。";
                if (_captureActiveTarget() != intent.Target) { throw new InvalidOperationException(stale); }
                try
                {
                    _controllerGuard.EnsureCommand(localApi, intent.Target.Generation, EndpointCommand.CloseConnection, stale);
                    await localApi.CloseAllConnectionsAsync(cancellationToken);
                    _controllerGuard.EnsureSession(localApi, intent.Target.Generation, stale);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _controllerGuard.EnsureSession(localApi, intent.Target.Generation, stale);
                    const string message = "节点已切换，但未能断开旧连接。";
                    _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "error",
                        $"节点已切换，但未能断开旧连接：{ErrorSanitizer.Sanitize(exception)}"));
                    _stateStore.Update(snapshot => snapshot with { ErrorMessage = message, Logs = _logs.Snapshot() });
                    _publish();
                    throw new InvalidOperationException(message, exception);
                }
            }
        }

        return intent;
    }

    public Task<int?> TestProxyDelayAsync(string proxy, CancellationToken cancellationToken = default) =>
        RequestDelayAsync(_proxyDelayOperations, new(_captureActiveTarget(), proxy), "节点测速",
            static (api, name, token) => api.TestDelayAsync(name, DelayTestUri, 5000, token),
            static document => MihomoDataParser.ParseDelay(document.RootElement), null, cancellationToken);

    public Task<IReadOnlyDictionary<string, int?>> TestProxyGroupDelayAsync(
        string group, EndpointCommandTarget? expectedTarget = null, CancellationToken cancellationToken = default) =>
        RequestDelayAsync(_proxyGroupDelayOperations, new(expectedTarget ?? _captureActiveTarget(), group), "代理组测速",
            static (api, name, token) => api.TestGroupDelayAsync(name, DelayTestUri, 5000, token),
            MihomoDataParser.ParseGroupDelays, _groupDelayCommitter, cancellationToken);

    private Task<T> RequestDelayAsync<T>(
        Dictionary<DelayKey, SingleFlightOperation<T>> operations, DelayKey key, string label,
        Func<MihomoApiClient, string, CancellationToken, Task<JsonDocument>> request,
        Func<JsonDocument, T> parse,
        Func<MihomoApiClient, long, T, CancellationToken, Task>? commitLocal,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.Name);
        bool local = key.Target.EndpointId == EndpointId.Local;
        string stale = local ? "测速期间核心会话已切换，请重新测速。" : "测速期间远程端点会话已切换，请重新测速。";
        lock (_delayOperationGate)
        {
            if (_captureActiveTarget() != key.Target) { throw new InvalidOperationException(stale); }
            if (!operations.TryGetValue(key, out SingleFlightOperation<T>? operation))
            {
                if (!TrimIdleOperations(operations, static item => item.IsBusy)) { throw new OperationBusyException(label); }
                operations[key] = operation = new(label);
            }
            return operation.RequestAsync(RunAsync, cancellationToken);
        }

        async Task<T> RunAsync(CancellationToken operationToken)
        {
            // Reserve the flight under the table lock, then release it before any controller work.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(operationToken, _runtimeCancellation);
            CancellationToken token = linked.Token;
            token.ThrowIfCancellationRequested();
            ThrowIfQuiescing();
            EndpointSession? remote = _remoteRefresh.CaptureActiveRemoteSession(EndpointCommand.TestDelay, stale);
            EndpointSessionStatusEventArgs status = _endpointSessions.Status;
            if (local != (remote is null)) { throw new InvalidOperationException(stale); }
            MihomoApiClient api = remote?.Api ?? _controllerGuard.Capture().Api;
            long generation = key.Target.Generation;
            EnsureCurrent();
            if (local) { _controllerGuard.EnsureCommand(api, generation, EndpointCommand.TestDelay, stale); }

            using JsonDocument response = await request(api, key.Name, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            EnsureCurrent();
            T result = parse(response);
            if (remote is not null)
            {
                if (!await _remoteRefresh.RefreshSnapshotAsync(remote, status, token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"远程{label}结果无法确认，请重试。");
                }
            }
            else if (commitLocal is not null)
            {
                await commitLocal(api, generation, result, token).ConfigureAwait(false);
            }
            EnsureCurrent();
            return result;

            void EnsureCurrent()
            {
                if (_captureActiveTarget() != key.Target || remote is not null && !_remoteRefresh.IsCurrentRemoteSession(remote, status))
                {
                    throw new InvalidOperationException(stale);
                }
                if (local) { _controllerGuard.EnsureSession(api, generation, stale); }
            }
        }
    }

    private static bool TrimIdleOperations<TKey, T>(Dictionary<TKey, T> operations, Func<T, bool> isBusy) where TKey : notnull
    {
        const int MaxRetainedOperations = 256;
        if (operations.Count < MaxRetainedOperations) { return true; }
        foreach ((TKey key, T value) in operations)
        {
            if (!isBusy(value)) { return operations.Remove(key); }
        }
        return false;
    }

    private void ThrowIfQuiescing()
    {
        if (_operationGate.IsQuiescing)
        {
            throw new RuntimeQuiescingException();
        }
    }
}
