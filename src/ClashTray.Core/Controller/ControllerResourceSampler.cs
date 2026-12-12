using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal enum ControllerReadCancellationPolicy { PropagateAll, PropagateRequested }

internal sealed record ControllerResourceRead<T>(
    bool Succeeded,
    T Value,
    Exception? Failure = null,
    TimeSpan? Elapsed = null,
    string? ErrorMessage = null);

internal sealed record ControllerSamples(
    ControllerResourceRead<(IReadOnlyList<ProxyGroup> Groups, IReadOnlyList<ProxyNode> Nodes)>? Proxies = null,
    ControllerResourceRead<TrafficSnapshot?>? Traffic = null,
    ControllerResourceRead<long?>? Memory = null,
    ControllerResourceRead<ControllerListData<ConnectionInfo>?>? Connections = null,
    ControllerResourceRead<ControllerListData<RuleInfo>?>? Rules = null,
    ControllerResourceRead<IReadOnlyList<ProviderStatus>?>? Providers = null,
    ControllerResourceRead<IReadOnlyList<ProviderStatus>?>? RuleProviders = null)
{
    public IReadOnlyList<ProxyGroup>? Groups => Proxies is { Succeeded: true } sample ? sample.Value.Groups : null;
    public IReadOnlyList<ProxyNode>? Nodes => Proxies is { Succeeded: true } sample ? sample.Value.Nodes : null;
    public int? ConnectionCount => Connections?.Value is { } data ? data.Summary?.ReportedCount ?? data.Items.Count : null;
}

internal static class ControllerResourceSampler
{
    private static readonly ControllerSamples Empty = new();

    public static async Task<ControllerSamples> ReadBatchAsync(
        MihomoApiClient api, ControllerDataDemand demand, ControllerReadCancellationPolicy policy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (demand == ControllerDataDemand.None) { return Empty; }

        List<Task> pending = new(7);
        Task<ControllerResourceRead<(IReadOnlyList<ProxyGroup> Groups, IReadOnlyList<ProxyNode> Nodes)>>? proxies = demand.HasFlag(ControllerDataDemand.Proxies)
            ? Start(api.GetProxiesAsync, MihomoDataParser.ParseProxies, static () => ([], [])) : null;
        Task<ControllerResourceRead<TrafficSnapshot?>>? traffic = demand.HasFlag(ControllerDataDemand.Metrics)
            ? Start<TrafficSnapshot?>(api.GetTrafficAsync, MihomoDataParser.ParseTraffic, static () => null) : null;
        Task<ControllerResourceRead<long?>>? memory = demand.HasFlag(ControllerDataDemand.Metrics)
            ? Start<long?>(api.GetMemoryAsync, static doc => MihomoDataParser.ParseMemoryBytes(doc), static () => null) : null;
        Task<ControllerResourceRead<ControllerListData<ConnectionInfo>?>>? connections = demand.HasFlag(ControllerDataDemand.Connections)
            ? Start<ControllerListData<ConnectionInfo>?>(api.GetConnectionsAsync, MihomoDataParser.ParseConnectionsWithSummary, static () => null) : null;
        Task<ControllerResourceRead<ControllerListData<RuleInfo>?>>? rules = demand.HasFlag(ControllerDataDemand.Rules)
            ? Start<ControllerListData<RuleInfo>?>(api.GetRulesAsync, MihomoDataParser.ParseRulesWithSummary, static () => null) : null;
        Task<ControllerResourceRead<IReadOnlyList<ProviderStatus>?>>? providers = demand.HasFlag(ControllerDataDemand.Providers)
            ? Start<IReadOnlyList<ProviderStatus>?>(api.GetProvidersAsync, static doc => MihomoDataParser.ParseProviders(doc, "proxy"), static () => null) : null;
        Task<ControllerResourceRead<IReadOnlyList<ProviderStatus>?>>? ruleProviders = demand.HasFlag(ControllerDataDemand.Providers)
            ? Start<IReadOnlyList<ProviderStatus>?>(api.GetRuleProvidersAsync, static doc => MihomoDataParser.ParseProviders(doc, "rule"), static () => null) : null;

        await Task.WhenAll(pending).ConfigureAwait(false);
        return new(
            proxies is null ? null : await proxies.ConfigureAwait(false),
            traffic is null ? null : await traffic.ConfigureAwait(false),
            memory is null ? null : await memory.ConfigureAwait(false),
            connections is null ? null : await connections.ConfigureAwait(false),
            rules is null ? null : await rules.ConfigureAwait(false),
            providers is null ? null : await providers.ConfigureAwait(false),
            ruleProviders is null ? null : await ruleProviders.ConfigureAwait(false));

        Task<ControllerResourceRead<T>> Start<T>(Func<CancellationToken, Task<JsonDocument>> request,
            Func<JsonDocument, T> parse, Func<T> fallback)
        {
            Task<ControllerResourceRead<T>> task = ReadDocumentAsync(() => request(cancellationToken), parse, fallback, cancellationToken, policy);
            pending.Add(task);
            return task;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional resource failures become typed results preserving confirmed data; cancellation propagation is selected explicitly at the session boundary.")]
    public static async Task<ControllerResourceRead<T>> ReadDocumentAsync<T>(
        Func<Task<JsonDocument>> request,
        Func<JsonDocument, T> parse,
        Func<T> fallback,
        CancellationToken cancellationToken,
        ControllerReadCancellationPolicy cancellationPolicy = ControllerReadCancellationPolicy.PropagateAll)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using JsonDocument document = await request().ConfigureAwait(false);
            return new(true, parse(document), Elapsed: Stopwatch.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested
            || cancellationPolicy == ControllerReadCancellationPolicy.PropagateAll)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new(false, fallback(), exception, Stopwatch.GetElapsedTime(started), ErrorSanitizer.Sanitize(exception));
        }
    }
}
