using System.Collections.ObjectModel;
using ClashTray.Contracts;

namespace ClashTray.Core;

/// <summary>
/// Owns the remote endpoint catalog: metadata/credential/certificate stores,
/// provisioning and removal coordination, catalog load, and reconciliation of
/// the catalog against the live session. The session manager itself stays with
/// <see cref="ClashTrayRuntime"/> because its transport construction is
/// entangled with the runtime-owned controller pipeline; mutation admission
/// stays on the runtime's exclusive gate lane.
/// </summary>
internal sealed class EndpointCatalogCoordinator
{
    private readonly OperationGate _operationGate;
    private readonly EndpointSessionManager _sessions;
    private readonly EndpointStore _store;
    private readonly EndpointRemovalCoordinator _removalCoordinator;
    private readonly EndpointProvisioningCoordinator _provisioningCoordinator;
    private readonly Func<int> _localControllerPortAccessor;
    private readonly Action _publish;
    private readonly object _catalogGate = new();
    private EndpointStoreLoadResult _saved = new([], EndpointStoreLoadStatus.FirstRun, false, null);
    private ReadOnlyCollection<EndpointDescriptor>? _endpoints;
    private readonly EndpointCredentialCleanup _cleanup;

    public EndpointCatalogCoordinator(
        OperationGate operationGate,
        EndpointSessionManager sessions,
        EndpointStore store,
        EndpointSecretStore secretStore,
        EndpointCertificateStore certificateStore,
        Func<AppSettings> settingsAccessor,
        Action publish,
        Func<int>? localControllerPortAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(operationGate);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(secretStore);
        ArgumentNullException.ThrowIfNull(certificateStore);
        ArgumentNullException.ThrowIfNull(settingsAccessor);
        ArgumentNullException.ThrowIfNull(publish);
        _operationGate = operationGate;
        _sessions = sessions;
        _store = store;
        _localControllerPortAccessor = localControllerPortAccessor
            ?? (() => settingsAccessor().ControllerPort);
        _publish = publish;
        _removalCoordinator = new EndpointRemovalCoordinator(
            store,
            secretStore,
            certificateStore,
            sessions);
        _cleanup = new EndpointCredentialCleanup(store, secretStore, certificateStore);
        _provisioningCoordinator = new EndpointProvisioningCoordinator(
            store,
            secretStore,
            certificateStore);
    }

    internal IReadOnlyList<EndpointDescriptor> Endpoints
    {
        get
        {
            lock (_catalogGate) { return GetEndpointsUnderLock(); }
        }
    }

    internal EndpointStoreLoadStatus StoreStatus { get { lock (_catalogGate) { return _saved.Status; } } }
    internal string? StoreMessage { get { lock (_catalogGate) { return _saved.Message; } } }

    internal (IReadOnlyList<EndpointDescriptor> Endpoints, EndpointSessionStatusEventArgs Status, EndpointSession? Session) CaptureSelection()
    {
        lock (_catalogGate)
        {
            (EndpointSessionStatusEventArgs status, EndpointSession? session) = _sessions.CaptureSelection();
            return (GetEndpointsUnderLock(), status, session);
        }
    }

    private ReadOnlyCollection<EndpointDescriptor> GetEndpointsUnderLock()
    {
        int port = _localControllerPortAccessor();
        if (_endpoints is null || _endpoints[0].BaseUri.Port != port)
        {
            EndpointDescriptor[] descriptors = [ControllerEndpointFactory.CreateLocal(port), .. _saved.Endpoints.Select(row => row.Descriptor)];
            _endpoints = Array.AsReadOnly(descriptors);
        }
        return _endpoints;
    }

    internal async Task<EndpointCatalogLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        EndpointCatalogLoadResult result;
        Task<bool> disconnect;
        using (OperationGate.Lease lease = await EndpointStore.Transactions.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            EndpointStoreLoadResult loaded = await _store.ReadUnderLeaseAsync(cancellationToken).ConfigureAwait(false);
            (loaded, _) = await _cleanup.RecoverUnderLeaseAsync(loaded).ConfigureAwait(false);
            lock (_catalogGate)
            {
                EndpointStoreLoadResult previous = _saved;
                _saved = loaded;
                _endpoints = null;
                // The session is detached under its own lock before callbacks or transport disposal run.
                disconnect = _sessions.DisconnectAsync(CancellationToken.None, status =>
                    status.Endpoint.Kind == EndpointKind.Remote && !CanRetainSession(status.Endpoint, previous, loaded));
                result = new(GetEndpointsUnderLock(), loaded.Status, loaded.Message);
            }
        }
        await disconnect.ConfigureAwait(false);
        _publish();
        return result;
    }

    private static bool CanRetainSession(EndpointDescriptor selected, EndpointStoreLoadResult previous, EndpointStoreLoadResult loaded)
    {
        EndpointRecord? before = previous.Endpoints.FirstOrDefault(row => row.Descriptor.Id == selected.Id);
        EndpointRecord? after = loaded.Endpoints.FirstOrDefault(row => row.Descriptor.Id == selected.Id);
        return before is not null && after?.Descriptor == selected
            && string.Equals(before.SecretReference, after.SecretReference, StringComparison.OrdinalIgnoreCase)
            && string.Equals(before.CertificateReference, after.CertificateReference, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<EndpointSession?> SelectAsync(EndpointId endpointId, CancellationToken cancellationToken, Action<long>? accepted = null)
    {
        if (endpointId == EndpointId.Local)
        {
            await _sessions.DisconnectAsync(cancellationToken, accepted: accepted).ConfigureAwait(false);
            return null;
        }

        Task<EndpointSession?> selection;
        lock (_catalogGate)
        {
            selection = _sessions.SelectAsync(RequireEnabledEndpoint(endpointId), accepted, cancellationToken);
        }
        return await selection.ConfigureAwait(false);
    }

    internal async Task<EndpointHandshakeResult> TestAsync(
        EndpointId endpointId,
        CancellationToken cancellationToken)
    {
        if (endpointId == EndpointId.Local)
        {
            throw new InvalidOperationException("只读连接测试仅适用于远程端点。");
        }

        EndpointDescriptor endpoint;
        lock (_catalogGate) { endpoint = RequireEnabledEndpoint(endpointId); }
        return await _sessions.TestAsync(endpoint, cancellationToken)
            .ConfigureAwait(false);
    }

    internal Task DisconnectAsync() => _sessions.DisconnectAsync();

    internal async Task<EndpointCatalogLoadResult> SaveAsync(
        EndpointRecord endpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        using (OperationGate.Lease operationLease = await _operationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            await _store.UpsertAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return await LoadAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<EndpointCatalogLoadResult> ProvisionAsync(
        EndpointDescriptor descriptor,
        string? secret,
        ReadOnlyMemory<byte>? customCaCertificate,
        DateTimeOffset? insecureHttpAcknowledgedAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        using (OperationGate.Lease operationLease = await _operationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            await _provisioningCoordinator.ProvisionAsync(
                    descriptor,
                    secret,
                    customCaCertificate,
                    insecureHttpAcknowledgedAtUtc,
                    cancellationToken)
                .ConfigureAwait(false);
            return await LoadAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<EndpointCatalogLoadResult> UpdateAsync(
        EndpointId endpointId,
        EndpointDescriptor descriptor,
        string? secret,
        ReadOnlyMemory<byte>? customCaCertificate,
        DateTimeOffset? insecureHttpAcknowledgedAtUtc,
        CancellationToken cancellationToken,
        EndpointDescriptor? originalDetails = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        using (OperationGate.Lease operationLease = await _operationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            await _provisioningCoordinator.ApplyAsync(
                    endpointId,
                    descriptor,
                    secret,
                    customCaCertificate,
                    insecureHttpAcknowledgedAtUtc,
                    cancellationToken,
                    originalDetails)
                .ConfigureAwait(false);
            return await LoadAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal async Task<EndpointRemovalResult> RemoveAsync(
        EndpointId endpointId,
        CancellationToken cancellationToken)
    {
        using (OperationGate.Lease operationLease = await _operationGate.AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            try { return await _removalCoordinator.RemoveAsync(endpointId, cancellationToken).ConfigureAwait(false); }
            finally { await LoadAsync(CancellationToken.None).ConfigureAwait(false); }
        }
    }

    internal async Task<EndpointRecord?> ResolveRecordAsync(
        EndpointId endpointId,
        CancellationToken cancellationToken)
    {
        EndpointStoreLoadResult loaded = await _store.LoadAsync(cancellationToken)
            .ConfigureAwait(false);
        if (loaded.Status == EndpointStoreLoadStatus.ReadFailed)
        {
            throw new IOException(loaded.Message ?? "端点元数据无法读取。");
        }

        return loaded.Endpoints.FirstOrDefault(endpoint => endpoint.Descriptor.Id == endpointId);
    }

    private EndpointDescriptor RequireEnabledEndpoint(EndpointId endpointId)
    {
        EndpointDescriptor? endpoint = _saved.Endpoints.FirstOrDefault(row => row.Descriptor.Id == endpointId)?.Descriptor;
        if (endpoint is null)
        {
            throw new KeyNotFoundException($"未找到端点 {endpointId.Value}。");
        }

        if (!endpoint.IsEnabled)
        {
            throw new InvalidOperationException($"端点 {endpoint.DisplayName} 已被禁用。");
        }

        return endpoint;
    }

}
