using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record MihomoControllerSnapshotData(
    CoreStatus Status,
    IReadOnlyList<ProxyGroup> ProxyGroups,
    IReadOnlyList<ProxyNode> ProxyNodes,
    IReadOnlyList<ConnectionInfo> Connections,
    IReadOnlyList<RuleInfo> Rules,
    IReadOnlyList<ProviderStatus> Providers,
    IReadOnlyList<ProviderStatus> RuleProviders,
    IReadOnlyList<LogEntry> Logs,
    string? ErrorMessage,
    DateTimeOffset? LastConfirmedAt = null,
    ControllerListSummary? ConnectionsSummary = null,
    ControllerListSummary? RulesSummary = null)
{
    internal const string ConfigurationResource = "配置";
    internal const string ProxyResource = "代理";
    internal IReadOnlyDictionary<string, string>? ResourceErrors { get; init; }
    internal ControllerDataDemand FailedDemand { get; init; }

    internal static CoreStatus InitialStatus(CoreState state, string? version = null, string? error = null) =>
        new(state, version, ConfigurationName: null, ProxyMode.Rule,
            UploadBytesPerSecond: 0, DownloadBytesPerSecond: 0, UploadBytes: 0, DownloadBytes: 0,
            ConnectionCount: 0, MemoryBytes: 0, ErrorMessage: error);
}

/// <summary>
/// Reads the bounded, read-only Controller data used by an active endpoint snapshot.
/// Each optional endpoint is isolated so one unavailable resource does not erase confirmed data.
/// </summary>
public sealed class MihomoControllerSnapshotReader
{
    public static Task<MihomoControllerSnapshotData> ReadAsync(
        MihomoApiClient api,
        string? version,
        string logSource,
        MihomoControllerSnapshotData? previous = null,
        bool includeLogs = true,
        CancellationToken cancellationToken = default) =>
        ReadWithDemandAsync(api, version, logSource, previous, includeLogs, ControllerDataDemand.All, cancellationToken);

    internal static async Task<MihomoControllerSnapshotData> ReadWithDemandAsync(
        MihomoApiClient api,
        string? version,
        string logSource,
        MihomoControllerSnapshotData? previous,
        bool includeLogs,
        ControllerDataDemand demand,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentException.ThrowIfNullOrWhiteSpace(logSource);

        CoreStatus previousStatus = previous?.Status ?? MihomoControllerSnapshotData.InitialStatus(CoreState.Running, version);
        Task<ControllerResourceRead<ProxyMode>> configurationTask = ControllerResourceSampler.ReadDocumentAsync(
            () => api.GetConfigurationAsync(force: false, cancellationToken), MihomoDataParser.RequireMode,
            () => previousStatus.Mode, cancellationToken);
        Task<ControllerSamples> batchTask = ControllerResourceSampler.ReadBatchAsync(api, demand, ControllerReadCancellationPolicy.PropagateAll, cancellationToken);
        Task<ControllerResourceRead<IReadOnlyList<LogEntry>>>? logsTask = includeLogs ? ControllerResourceSampler.ReadDocumentAsync(
            () => api.GetLogsAsync(cancellationToken: cancellationToken), document => MihomoDataParser.ParseLogs(document, logSource),
            () => previous?.Logs ?? [], cancellationToken) : null;
        await Task.WhenAll(configurationTask, batchTask, logsTask ?? Task.CompletedTask).ConfigureAwait(false);
        ControllerResourceRead<ProxyMode> configuration = await configurationTask.ConfigureAwait(false);
        ControllerSamples samples = await batchTask.ConfigureAwait(false);
        ControllerResourceRead<IReadOnlyList<LogEntry>>? logs = logsTask is null ? null : await logsTask.ConfigureAwait(false);

        Dictionary<string, string>? errors = null;
        ControllerDataDemand failedDemand = ControllerDataDemand.None;
        Observe(MihomoControllerSnapshotData.ConfigurationResource, configuration);
        Observe(MihomoControllerSnapshotData.ProxyResource, samples.Proxies, ControllerDataDemand.Proxies);
        Observe("流量", samples.Traffic, ControllerDataDemand.Metrics);
        Observe("内存", samples.Memory, ControllerDataDemand.Metrics);
        Observe("连接", samples.Connections, ControllerDataDemand.Connections);
        Observe("规则", samples.Rules, ControllerDataDemand.Rules);
        Observe("代理 Provider", samples.Providers, ControllerDataDemand.Providers);
        Observe("规则 Provider", samples.RuleProviders, ControllerDataDemand.Providers);
        Observe("日志", logs);
        string? errorMessage = errors is null ? null
            : $"远程 Controller 部分数据刷新失败：{string.Join("；", errors.Select(pair => $"{pair.Key}：{pair.Value}"))}";

        TrafficSnapshot? traffic = samples.Traffic?.Value;
        CoreStatus status = previousStatus with
        {
            State = CoreState.Running,
            Version = version ?? previousStatus.Version,
            Mode = configuration.Value,
            UploadBytesPerSecond = traffic?.UploadBytesPerSecond ?? previousStatus.UploadBytesPerSecond,
            DownloadBytesPerSecond = traffic?.DownloadBytesPerSecond ?? previousStatus.DownloadBytesPerSecond,
            UploadBytes = traffic?.UploadBytes ?? previousStatus.UploadBytes,
            DownloadBytes = traffic?.DownloadBytes ?? previousStatus.DownloadBytes,
            ConnectionCount = samples.ConnectionCount ?? previousStatus.ConnectionCount,
            MemoryBytes = samples.Memory?.Value ?? previousStatus.MemoryBytes,
            ErrorMessage = errorMessage,
            TrafficAvailable = traffic is not null || previousStatus.TrafficAvailable,
            MemoryAvailable = samples.Memory?.Succeeded == true || previousStatus.MemoryAvailable
        };

        ControllerListData<ConnectionInfo>? connections = samples.Connections?.Value;
        ControllerListData<RuleInfo>? rules = samples.Rules?.Value;
        return new MihomoControllerSnapshotData(
            status,
            SnapshotDataComparer.ReuseIfEqual(previous?.ProxyGroups, samples.Groups, SnapshotDataComparer.ProxyGroupsEqual),
            SnapshotDataComparer.ReuseIfEqual(previous?.ProxyNodes, samples.Nodes, SnapshotDataComparer.ProxyNodesEqual),
            SnapshotDataComparer.ReuseIfEqual(previous?.Connections, connections?.Items),
            SnapshotDataComparer.ReuseIfEqual(previous?.Rules, rules?.Items),
            SnapshotDataComparer.ReuseIfEqual(previous?.Providers, samples.Providers?.Value),
            SnapshotDataComparer.ReuseIfEqual(previous?.RuleProviders, samples.RuleProviders?.Value),
            logs?.Value ?? previous?.Logs ?? [],
            errorMessage,
            errorMessage is null ? DateTimeOffset.UtcNow : previous?.LastConfirmedAt,
            connections is null ? previous?.ConnectionsSummary : connections.Summary,
            rules is null ? previous?.RulesSummary : rules.Summary) { ResourceErrors = errors, FailedDemand = failedDemand };

        void Observe<T>(string resource, ControllerResourceRead<T>? sample, ControllerDataDemand resourceDemand = ControllerDataDemand.None)
        {
            if (sample?.Succeeded == true) { return; }
            string? detail = sample?.ErrorMessage ?? previous?.ResourceErrors?.GetValueOrDefault(resource);
            if (detail is not null)
            {
                (errors ??= new(StringComparer.Ordinal))[resource] = detail;
                failedDemand |= resourceDemand;
            }
        }
    }
}
