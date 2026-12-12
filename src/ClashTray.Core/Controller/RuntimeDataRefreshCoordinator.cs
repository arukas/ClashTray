using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record ProxyDataResult(
    bool Succeeded,
    IReadOnlyList<ProxyGroup> Groups,
    IReadOnlyList<ProxyNode> Nodes);

internal readonly record struct CoreBindingEpochs(
    long LifecycleEpoch,
    long ProcessGeneration,
    long ControllerGeneration);

/// <summary>
/// Records a controller communication failure with phase, endpoint path, retry
/// count and optional measured duration. Implemented by
/// <see cref="ClashTrayRuntime"/> so the hosting mode (service vs local) stays
/// attached to the message.
/// </summary>
internal delegate void ControllerFailureLogger(
    string phase,
    string path,
    Exception exception,
    int retryCount,
    TimeSpan? elapsed);

/// <summary>
/// Commits local samples only while the core binding is current. Scoped mode
/// and selection confirmations share the same refresh lock.
/// </summary>
internal sealed class RuntimeDataRefreshCoordinator
{
    private readonly RuntimeStateStore _stateStore;
    private readonly ControllerSessionGuard _controllerGuard;
    private readonly SemaphoreSlim _dataRefreshLock;
    private readonly Func<CoreBindingEpochs> _captureEpochs;
    private readonly Func<MihomoApiClient, long, long, long, bool> _isCurrentCoreBinding;
    private readonly ControllerFailureLogger _failureLogger;
    private readonly Func<CancellationToken, Task> _requestThrottledPublish;
    private readonly Action _publish;

    public RuntimeDataRefreshCoordinator(
        RuntimeStateStore stateStore,
        ControllerSessionGuard controllerGuard,
        SemaphoreSlim dataRefreshLock,
        Func<CoreBindingEpochs> captureEpochs,
        Func<MihomoApiClient, long, long, long, bool> isCurrentCoreBinding,
        ControllerFailureLogger failureLogger,
        Func<CancellationToken, Task> requestThrottledPublish,
        Action publish)
    {
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(controllerGuard);
        ArgumentNullException.ThrowIfNull(dataRefreshLock);
        ArgumentNullException.ThrowIfNull(captureEpochs);
        ArgumentNullException.ThrowIfNull(isCurrentCoreBinding);
        ArgumentNullException.ThrowIfNull(failureLogger);
        ArgumentNullException.ThrowIfNull(requestThrottledPublish);
        ArgumentNullException.ThrowIfNull(publish);
        _stateStore = stateStore;
        _controllerGuard = controllerGuard;
        _dataRefreshLock = dataRefreshLock;
        _captureEpochs = captureEpochs;
        _isCurrentCoreBinding = isCurrentCoreBinding;
        _failureLogger = failureLogger;
        _requestThrottledPublish = requestThrottledPublish;
        _publish = publish;
    }

    internal async Task RefreshOptionalDataAsync(
        MihomoApiClient api,
        CancellationToken cancellationToken,
        ControllerDataDemand demand = ControllerDataDemand.All)
    {
        if (demand == ControllerDataDemand.None)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        CoreBindingEpochs epochs = _captureEpochs();
        await _dataRefreshLock.WaitAsync(cancellationToken);
        try
        {
            if (!IsCurrentBinding(api, epochs)) { return; }
            ControllerSamples samples = await ReadSamplesAsync(api, demand, cancellationToken);
            if (!IsCurrentBinding(api, epochs)) { return; }

            bool committed = _stateStore.TryUpdate(
                snapshot => snapshot.Core.State == CoreState.Running && IsCurrentBinding(api, epochs),
                snapshot => ApplySamples(snapshot, samples), out _);
            if (committed)
            {
                await _requestThrottledPublish(cancellationToken);
            }
        }
        finally
        {
            _dataRefreshLock.Release();
        }
    }

    private static RuntimeSnapshot ApplySamples(RuntimeSnapshot snapshot, ControllerSamples samples)
    {
        CoreStatus core = snapshot.Core;
        TrafficSnapshot? traffic = samples.Traffic?.Value;
        (IReadOnlyList<ProxyGroup> groups, IReadOnlyList<ProxyNode> nodes) = samples.Proxies is { Succeeded: true } result
            ? result.Value : (snapshot.ProxyGroups, snapshot.ProxyNodes);
        ControllerListData<ConnectionInfo>? connections = samples.Connections?.Value;
        ControllerListData<RuleInfo>? rules = samples.Rules?.Value;
        return snapshot with
        {
            Core = core with
            {
                UploadBytes = traffic?.UploadBytes ?? core.UploadBytes,
                DownloadBytes = traffic?.DownloadBytes ?? core.DownloadBytes,
                UploadBytesPerSecond = traffic?.UploadBytesPerSecond ?? core.UploadBytesPerSecond,
                DownloadBytesPerSecond = traffic?.DownloadBytesPerSecond ?? core.DownloadBytesPerSecond,
                TrafficAvailable = samples.Traffic?.Succeeded ?? core.TrafficAvailable,
                ConnectionCount = samples.ConnectionCount ?? core.ConnectionCount,
                MemoryBytes = samples.Memory?.Value ?? core.MemoryBytes,
                MemoryAvailable = samples.Memory?.Succeeded ?? core.MemoryAvailable
            },
            ProxyGroups = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyGroups, groups, SnapshotDataComparer.ProxyGroupsEqual),
            ProxyNodes = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyNodes, nodes, SnapshotDataComparer.ProxyNodesEqual),
            Connections = SnapshotDataComparer.ReuseIfEqual(snapshot.Connections, connections?.Items ?? snapshot.Connections),
            ConnectionsSummary = connections is null ? snapshot.ConnectionsSummary : connections.Summary,
            Rules = SnapshotDataComparer.ReuseIfEqual(snapshot.Rules, rules?.Items ?? snapshot.Rules),
            RulesSummary = rules is null ? snapshot.RulesSummary : rules.Summary,
            Providers = SnapshotDataComparer.ReuseIfEqual(snapshot.Providers, samples.Providers?.Value ?? snapshot.Providers),
            RuleProviders = SnapshotDataComparer.ReuseIfEqual(snapshot.RuleProviders, samples.RuleProviders?.Value ?? snapshot.RuleProviders)
        };
    }

    internal async Task<ProxyMode> RefreshModeSnapshotAsync(
        MihomoApiClient api,
        long generation,
        CancellationToken cancellationToken)
    {
        await _dataRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _controllerGuard.EnsureSession(api, generation, "模式刷新期间核心会话已切换，请重试。");
            using JsonDocument configuration = await api.GetConfigurationAsync(
                force: false,
                cancellationToken);
            _controllerGuard.EnsureSession(api, generation, "模式刷新期间核心会话已切换，请重试。");
            ProxyMode confirmedMode = MihomoDataParser.RequireMode(configuration);

            _stateStore.Update(snapshot => snapshot with { Core = snapshot.Core with { Mode = confirmedMode } });
            _publish();
            return confirmedMode;
        }
        finally
        {
            _dataRefreshLock.Release();
        }
    }

    internal async Task<IReadOnlyList<ProxyGroup>> RefreshProxySelectionSnapshotAsync(
        MihomoApiClient api,
        long generation,
        CancellationToken cancellationToken)
    {
        await _dataRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _controllerGuard.EnsureSession(api, generation, "节点刷新期间核心会话已切换，请重试。");
            using JsonDocument proxies = await api.GetProxiesAsync(cancellationToken);
            _controllerGuard.EnsureSession(api, generation, "节点刷新期间核心会话已切换，请重试。");
            (IReadOnlyList<ProxyGroup> groups, IReadOnlyList<ProxyNode> nodes) = MihomoDataParser.ParseProxies(proxies);
            _stateStore.Update(snapshot => snapshot with
            {
                ProxyGroups = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyGroups, groups, SnapshotDataComparer.ProxyGroupsEqual),
                ProxyNodes = SnapshotDataComparer.ReuseIfEqual(snapshot.ProxyNodes, nodes, SnapshotDataComparer.ProxyNodesEqual)
            });
            _publish();
            return groups;
        }
        finally
        {
            _dataRefreshLock.Release();
        }
    }

    internal async Task<ProxyDataResult> TryGetProxyDataAsync(MihomoApiClient api, CancellationToken cancellationToken)
    {
        ControllerSamples samples = await ReadSamplesAsync(api, ControllerDataDemand.Proxies, cancellationToken).ConfigureAwait(false);
        if (samples.Proxies is { Succeeded: true } result) { return new(true, result.Value.Groups, result.Value.Nodes); }
        RuntimeSnapshot previous = _stateStore.Snapshot;
        return new(false, previous.ProxyGroups, previous.ProxyNodes);
    }

    private async Task<ControllerSamples> ReadSamplesAsync(MihomoApiClient api, ControllerDataDemand demand, CancellationToken cancellationToken)
    {
        ControllerSamples samples = await ControllerResourceSampler.ReadBatchAsync(
            api, demand, ControllerReadCancellationPolicy.PropagateRequested, cancellationToken).ConfigureAwait(false);
        Log(samples.Proxies, "代理数据刷新", "/proxies");
        Log(samples.Traffic, "指标刷新", "/traffic", true);
        Log(samples.Memory, "指标刷新", "/memory", true);
        Log(samples.Connections, "连接数据刷新", "/connections");
        Log(samples.Rules, "规则数据刷新", "/rules");
        Log(samples.Providers, "Provider 数据刷新", "/providers/proxies");
        Log(samples.RuleProviders, "Provider 数据刷新", "/providers/rules");
        return samples;

        void Log<T>(ControllerResourceRead<T>? result, string phase, string path, bool timed = false)
        {
            if (result?.Failure is Exception error) { _failureLogger(phase, path, error, 0, timed ? result.Elapsed : null); }
        }
    }

    private bool IsCurrentBinding(MihomoApiClient api, CoreBindingEpochs epochs) =>
        _isCurrentCoreBinding(
            api,
            epochs.ControllerGeneration,
            epochs.LifecycleEpoch,
            epochs.ProcessGeneration);
}
