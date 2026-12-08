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

// Read-only resource policy shared by local and remote sessions. Callers own
// demand, fallback freshness, session admission and state commits.
internal static class ControllerResourceSampler
{
    public static Task<ControllerResourceRead<T>> ReadOptionalDocumentAsync<T>(
        bool include,
        Func<Task<JsonDocument>> request,
        Func<JsonDocument, T> parse,
        T fallback,
        CancellationToken cancellationToken) => include
        ? ReadDocumentAsync(request, parse, () => fallback, cancellationToken)
        : Task.FromResult(new ControllerResourceRead<T>(false, fallback));

    public static Task<ControllerResourceRead<T>> ReadDocumentAsync<T>(
        Func<Task<JsonDocument>> request,
        Func<JsonDocument, T> parse,
        Func<T> fallback,
        CancellationToken cancellationToken,
        ControllerReadCancellationPolicy cancellationPolicy = ControllerReadCancellationPolicy.PropagateAll) =>
        ReadAsync(async () =>
        {
            using JsonDocument document = await request().ConfigureAwait(false);
            return parse(document);
        }, fallback, cancellationPolicy, cancellationToken);

    public static async Task<(ControllerResourceRead<IReadOnlyList<ProviderStatus>> Proxy, ControllerResourceRead<IReadOnlyList<ProviderStatus>> Rule)> ReadProvidersAsync(
        MihomoApiClient api, Func<bool, IReadOnlyList<ProviderStatus>> fallback, bool include,
        CancellationToken cancellationToken, ControllerReadCancellationPolicy cancellationPolicy = ControllerReadCancellationPolicy.PropagateAll)
    {
        Task<ControllerResourceRead<IReadOnlyList<ProviderStatus>>> Read(bool rules) => include
            ? ReadDocumentAsync(() => rules ? api.GetRuleProvidersAsync(cancellationToken) : api.GetProvidersAsync(cancellationToken),
                document => MihomoDataParser.ParseProviders(document, rules ? "rule" : "proxy"),
                () => fallback(rules), cancellationToken, cancellationPolicy)
            : Task.FromResult(new ControllerResourceRead<IReadOnlyList<ProviderStatus>>(false, fallback(rules)));

        Task<ControllerResourceRead<IReadOnlyList<ProviderStatus>>> proxy = Read(false);
        Task<ControllerResourceRead<IReadOnlyList<ProviderStatus>>> rule = Read(true);
        await Task.WhenAll(proxy, rule).ConfigureAwait(false);
        return (await proxy.ConfigureAwait(false), await rule.ConfigureAwait(false));
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional resource failures become typed results preserving confirmed data; cancellation propagation is selected explicitly at the session boundary.")]
    private static async Task<ControllerResourceRead<T>> ReadAsync<T>(
        Func<Task<T>> read,
        Func<T> fallback,
        ControllerReadCancellationPolicy cancellationPolicy,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            T value = await read().ConfigureAwait(false);
            return new(true, value, Elapsed: Stopwatch.GetElapsedTime(started));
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
