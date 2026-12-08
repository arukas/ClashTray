using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record EndpointRemovalResult(
    bool Removed,
    bool SessionDisconnected,
    bool SecretRemoved,
    bool CertificateRemoved);

/// <summary>
/// Removes a remote endpoint and the protected material that is no longer referenced.
/// </summary>
public sealed class EndpointRemovalCoordinator
{
    private readonly EndpointStore _endpointStore;
    private readonly EndpointCredentialCleanup _cleanup;
    private readonly EndpointSessionManager? _sessionManager;

    public EndpointRemovalCoordinator(
        EndpointStore endpointStore,
        EndpointSecretStore secretStore,
        EndpointCertificateStore certificateStore,
        EndpointSessionManager? sessionManager = null)
    {
        _endpointStore = endpointStore ?? throw new ArgumentNullException(nameof(endpointStore));
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(certificateStore);
        _cleanup = new(endpointStore, secretStore, certificateStore);
        _sessionManager = sessionManager;
    }

    public async Task<EndpointRemovalResult> RemoveAsync(
        EndpointId endpointId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(endpointId.Value);
        if (endpointId == EndpointId.Local)
        {
            throw new ArgumentException("本机端点不能删除。", nameof(endpointId));
        }

        EndpointRecord? target;
        EndpointStoreLoadResult committed;
        EndpointCleanupReferences removed;
        using (OperationGate.Lease lease = await EndpointStore.Transactions.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            EndpointStoreLoadResult loaded = await _endpointStore.ReadForEditAsync(cancellationToken).ConfigureAwait(false);
            target = loaded.Endpoints.FirstOrDefault(row => string.Equals(row.Descriptor.Id.Value, endpointId.Value, StringComparison.OrdinalIgnoreCase));
            if (target is not null)
            {
                loaded = await _endpointStore.WriteUnderLeaseAsync(loaded.Endpoints.Where(row => !ReferenceEquals(row, target)).ToArray(),
                    loaded.Pending.With(target.SecretReference, target.CertificateReference), cancellationToken).ConfigureAwait(false);
            }
            (committed, removed) = await _cleanup.RecoverUnderLeaseAsync(loaded).ConfigureAwait(false);
        }
        if (target is null) { return new(false, false, false, false); }
        bool disconnected = _sessionManager is not null && await _sessionManager.DisconnectAsync(CancellationToken.None,
            status => status.Endpoint.Id == target.Descriptor.Id).ConfigureAwait(false);
        if (committed.Pending.Secrets.Contains(target.SecretReference, StringComparer.OrdinalIgnoreCase)
            || committed.Pending.Certificates.Contains(target.CertificateReference, StringComparer.OrdinalIgnoreCase))
        {
            throw new IOException("端点已删除，受保护的凭据文件暂时无法清理。重新加载端点目录时将重试。");
        }
        return new(true, disconnected, removed.Secrets.Contains(target.SecretReference, StringComparer.OrdinalIgnoreCase),
            removed.Certificates.Contains(target.CertificateReference, StringComparer.OrdinalIgnoreCase));
    }
}
