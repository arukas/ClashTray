namespace ClashTray.Core;

internal sealed record EndpointCleanupReferences(IReadOnlyList<string> Secrets, IReadOnlyList<string> Certificates)
{
    internal static EndpointCleanupReferences Empty { get; } = new([], []);
    internal bool HasEntries => Secrets.Count != 0 || Certificates.Count != 0;

    internal EndpointCleanupReferences With(string? secret, string? certificate) =>
        new(Add(Secrets, secret), Add(Certificates, certificate));

    private static IReadOnlyList<string> Add(IReadOnlyList<string> names, string? name) =>
        name is null || names.Contains(name, StringComparer.OrdinalIgnoreCase) ? names : [.. names, name];
}

// Only reference names go into the catalog. Keeping them in the same atomic file as the endpoint rows
// lets restart distinguish referenced credentials from interrupted staging and retirement.
internal sealed class EndpointCredentialCleanup(EndpointStore store, EndpointSecretStore secrets, EndpointCertificateStore certificates)
{
    internal async Task<(EndpointStoreLoadResult Catalog, EndpointCleanupReferences Removed)> RecoverUnderLeaseAsync(EndpointStoreLoadResult catalog)
    {
        if (!catalog.Pending.HasEntries || catalog.Status != EndpointStoreLoadStatus.Loaded)
        {
            return (catalog, EndpointCleanupReferences.Empty);
        }
        (List<string> pendingSecrets, List<string> removedSecrets) = await CollectAsync(catalog.Pending.Secrets,
            catalog.Endpoints.Select(row => row.SecretReference), secrets.DeleteUnderLeaseAsync).ConfigureAwait(false);
        (List<string> pendingCertificates, List<string> removedCertificates) = await CollectAsync(catalog.Pending.Certificates,
            catalog.Endpoints.Select(row => row.CertificateReference), certificates.DeleteUnderLeaseAsync).ConfigureAwait(false);
        if (pendingSecrets.Count != catalog.Pending.Secrets.Count || pendingCertificates.Count != catalog.Pending.Certificates.Count)
        {
            try
            {
                catalog = await store.WriteUnderLeaseAsync(catalog.Endpoints, new(pendingSecrets, pendingCertificates), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The original receipt remains on disk. Deleting an already absent item is safe to repeat.
                System.Diagnostics.Trace.TraceWarning("Endpoint cleanup receipt retained: {0}", ErrorSanitizer.Sanitize(error));
            }
        }
        if (catalog.Pending.HasEntries) { catalog = catalog with { Message = "端点目录已读取，尚有凭据清理记录将在下次加载时重试。" }; }
        return (catalog, new(removedSecrets, removedCertificates));
    }

    private static async Task<(List<string> Pending, List<string> Removed)> CollectAsync(IReadOnlyList<string> candidates,
        IEnumerable<string?> referenced, Func<string, CancellationToken, Task<bool>> delete)
    {
        HashSet<string?> live = new(referenced, StringComparer.OrdinalIgnoreCase);
        List<string> pending = [];
        List<string> removed = [];
        foreach (string candidate in candidates)
        {
            if (live.Contains(candidate)) { continue; }
            try
            {
                if (await delete(candidate, CancellationToken.None).ConfigureAwait(false)) { removed.Add(candidate); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                pending.Add(candidate);
                System.Diagnostics.Trace.TraceWarning("Endpoint credential cleanup deferred: {0}", ErrorSanitizer.Sanitize(error));
            }
        }
        return (pending, removed);
    }
}
