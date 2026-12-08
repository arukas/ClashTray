using ClashTray.Contracts;

namespace ClashTray.Core;

/// <summary>
/// Creates or updates a remote endpoint and stores its optional secret/CA without connecting.
/// </summary>
public sealed class EndpointProvisioningCoordinator
{
    private readonly EndpointStore _endpointStore;
    private readonly EndpointSecretStore _secretStore;
    private readonly EndpointCertificateStore _certificateStore;
    private readonly EndpointCredentialCleanup _cleanup;

    public EndpointProvisioningCoordinator(
        EndpointStore endpointStore,
        EndpointSecretStore secretStore,
        EndpointCertificateStore certificateStore)
    {
        _endpointStore = endpointStore ?? throw new ArgumentNullException(nameof(endpointStore));
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _certificateStore = certificateStore ?? throw new ArgumentNullException(nameof(certificateStore));
        _cleanup = new(endpointStore, secretStore, certificateStore);
    }

    public Task<EndpointRecord> ProvisionAsync(
        EndpointDescriptor descriptor, string? secret, ReadOnlyMemory<byte>? customCaCertificate,
        DateTimeOffset? insecureHttpAcknowledgedAtUtc, CancellationToken cancellationToken = default) =>
        ApplyAsync(null, descriptor, secret, customCaCertificate, insecureHttpAcknowledgedAtUtc, cancellationToken);

    public Task<EndpointRecord> UpdateAsync(
        EndpointId endpointId, EndpointDescriptor descriptor, string? secret, ReadOnlyMemory<byte>? customCaCertificate,
        DateTimeOffset? insecureHttpAcknowledgedAtUtc, CancellationToken cancellationToken = default) =>
        ApplyAsync(endpointId, descriptor, secret, customCaCertificate, insecureHttpAcknowledgedAtUtc, cancellationToken);

    internal async Task<EndpointRecord> ApplyAsync(
        EndpointId? updateId, EndpointDescriptor descriptor, string? secret, ReadOnlyMemory<byte>? certificate,
        DateTimeOffset? acknowledgedAt, CancellationToken cancellationToken, EndpointDescriptor? originalDetails = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        EndpointDescriptorValidator.ValidateTransport(descriptor);
        string id = EndpointReferenceValidator.Normalize(descriptor.Id.Value, nameof(descriptor));
        if (descriptor.Kind != EndpointKind.Remote || string.Equals(id, EndpointId.Local.Value, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only remote endpoints can be provisioned.", nameof(descriptor));
        }
        if (updateId is { } target && !string.Equals(EndpointReferenceValidator.Normalize(target.Value, nameof(updateId)), id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The updated endpoint must keep the existing remote endpoint ID.", nameof(descriptor));
        }
        if ((descriptor.Security == EndpointTransportSecurity.HttpExplicitlyConfirmed) != acknowledgedAt.HasValue)
        {
            throw new ArgumentException("HTTP 风险确认时间必须与显式 HTTP 端点安全模式一致。", nameof(acknowledgedAt));
        }

        using OperationGate.Lease lease = await EndpointStore.Transactions.AcquireAsync(cancellationToken).ConfigureAwait(false);
        EndpointStoreLoadResult catalog = await _endpointStore.ReadForEditAsync(cancellationToken).ConfigureAwait(false);
        EndpointRecord? previous = catalog.Endpoints.FirstOrDefault(row =>
            string.Equals(row.Descriptor.Id.Value, id, StringComparison.OrdinalIgnoreCase));
        if (updateId is null && previous is not null) { throw new ArgumentException("端点 ID 已存在。", nameof(descriptor)); }
        if (updateId.HasValue && previous is null) { throw new KeyNotFoundException("要编辑的远程端点不存在。"); }
        if (originalDetails is not null && previous is not null)
        {
            if ((originalDetails with { IsEnabled = previous.Descriptor.IsEnabled }) != previous.Descriptor)
            {
                throw new InvalidOperationException("端点信息在编辑期间已更改。请重新选择该端点，核对连接信息后再保存。");
            }
            descriptor = descriptor with { IsEnabled = previous.Descriptor.IsEnabled };
        }
        bool customTrust = descriptor.Security == EndpointTransportSecurity.HttpsCustomCertificate;
        if (customTrust ? certificate is null && previous?.CertificateReference is null : certificate is not null)
        {
            throw new ArgumentException("自定义 CA 必须且只能用于 HTTPS 自定义信任端点。", nameof(certificate));
        }

        string? oldSecret = previous?.SecretReference;
        string? oldCa = previous?.CertificateReference;
        string? nextSecret = secret is { Length: 0 } ? null : oldSecret;
        string? nextCa = customTrust ? oldCa : null;
        if (!string.IsNullOrEmpty(secret))
        {
            EndpointSecretStoreLoadResult stored = await _secretStore.ReadUnderLeaseAsync(cancellationToken).ConfigureAwait(false);
            if (stored.Status == EndpointSecretStoreLoadStatus.ReadFailed) { throw new IOException(stored.Message); }
            if (oldSecret is null || !stored.Secrets.TryGetValue(oldSecret, out string? value) || !string.Equals(value, secret, StringComparison.Ordinal))
            {
                nextSecret = AllocateReference(id, "secret", stored.Secrets.Keys, catalog.Endpoints.Select(row => row.SecretReference));
            }
        }
        byte[]? canonicalCa = certificate is { } supplied ? EndpointCertificateStore.NormalizeCertificate(supplied.Span) : null;
        if (canonicalCa is not null)
        {
            EndpointCertificateStoreLoadResult stored = await _certificateStore.ReadUnderLeaseAsync(cancellationToken).ConfigureAwait(false);
            if (stored.Status == EndpointCertificateStoreLoadStatus.ReadFailed) { throw new IOException(stored.Message); }
            if (oldCa is null || !stored.Certificates.TryGetValue(oldCa, out byte[]? value) || !canonicalCa.AsSpan().SequenceEqual(value))
            {
                nextCa = AllocateReference(id, "ca", stored.Certificates.Keys, catalog.Endpoints.Select(row => row.CertificateReference));
            }
        }

        EndpointRecord updated = new(descriptor with { Id = previous?.Descriptor.Id ?? new EndpointId(id) },
            nextSecret, nextCa, acknowledgedAt, previous?.CreatedAtUtc, previous?.UpdatedAtUtc);
        string? stageSecret = nextSecret == oldSecret ? null : nextSecret;
        string? stageCa = nextCa == oldCa ? null : nextCa;
        if (stageSecret is not null || stageCa is not null)
        {
            catalog = await _endpointStore.WriteUnderLeaseAsync(catalog.Endpoints, catalog.Pending.With(stageSecret, stageCa), cancellationToken)
                .ConfigureAwait(false);
        }
        try
        {
            if (stageSecret is not null) { await _secretStore.SetUnderLeaseAsync(stageSecret, secret!, cancellationToken).ConfigureAwait(false); }
            if (stageCa is not null) { await _certificateStore.SetCanonicalUnderLeaseAsync(stageCa, canonicalCa!, cancellationToken).ConfigureAwait(false); }
            EndpointCleanupReferences retired = catalog.Pending.With(oldSecret != nextSecret ? oldSecret : null, oldCa != nextCa ? oldCa : null);
            catalog = await _endpointStore.UpsertUnderLeaseAsync(updated, catalog, retired, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Re-read the committed document before cleaning staged material. Recovery can also run after restart.
            await _cleanup.RecoverUnderLeaseAsync(await _endpointStore.ReadUnderLeaseAsync(CancellationToken.None).ConfigureAwait(false))
                .ConfigureAwait(false);
            throw;
        }
        await _cleanup.RecoverUnderLeaseAsync(catalog).ConfigureAwait(false);
        return updated;
    }

    private static string AllocateReference(string id, string suffix, IEnumerable<string> stored, IEnumerable<string?> referenced)
    {
        HashSet<string> occupied = new(stored, StringComparer.OrdinalIgnoreCase);
        foreach (string? reference in referenced) { if (reference is not null) { occupied.Add(reference); } }
        string candidate = $"{id}-{suffix}";
        while (candidate.Length > EndpointReferenceValidator.MaxReferenceCharacters || occupied.Contains(candidate))
        {
            candidate = $"{Guid.NewGuid():N}-{suffix}";
        }
        return candidate;
    }

}
