using System.Collections.Immutable;
using System.Collections.ObjectModel;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed class SnapshotEndpointCatalog : ReadOnlyCollection<EndpointDescriptor>
{
    private SnapshotEndpointCatalog(EndpointDescriptor local, ImmutableArray<EndpointDescriptor> endpoints)
        : base(endpoints) => Local = local;

    internal EndpointDescriptor Local { get; }

    internal static SnapshotEndpointCatalog Create(int port, IEnumerable<EndpointDescriptor> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        EndpointDescriptor local = ControllerEndpointFactory.CreateLocal(port);
        ImmutableArray<EndpointDescriptor>.Builder result = ImmutableArray.CreateBuilder<EndpointDescriptor>();
        result.Add(local);
        HashSet<EndpointId> ids = [EndpointId.Local];
        foreach (EndpointDescriptor endpoint in endpoints)
        {
            ArgumentNullException.ThrowIfNull(endpoint);
            if (endpoint.Id == EndpointId.Local)
            {
                continue;
            }

            if (endpoint.Kind != EndpointKind.Remote)
            {
                throw new ArgumentException(
                    "Snapshot endpoint summaries may contain remote endpoints only.",
                    nameof(endpoints));
            }

            Uri normalizedBaseUri = EndpointUriNormalizer.NormalizeBaseUri(
                endpoint.BaseUri,
                endpoint.Security == EndpointTransportSecurity.HttpExplicitlyConfirmed);
            bool isHttps = normalizedBaseUri.Scheme.Equals(
                Uri.UriSchemeHttps,
                StringComparison.OrdinalIgnoreCase);
            EndpointTransportSecurity expectedSecurity = isHttps
                ? EndpointTransportSecurity.HttpsSystemTrust
                : EndpointTransportSecurity.HttpExplicitlyConfirmed;
            if (endpoint.Security != EndpointTransportSecurity.HttpsCustomCertificate
                && endpoint.Security != expectedSecurity)
            {
                throw new ArgumentException(
                    "Snapshot endpoint security does not match its URI.",
                    nameof(endpoints));
            }

            if (!ids.Add(endpoint.Id))
            {
                throw new ArgumentException(
                    "Snapshot endpoint IDs must be unique.",
                    nameof(endpoints));
            }

            result.Add(string.Equals(endpoint.BaseUri.OriginalString, normalizedBaseUri.OriginalString, StringComparison.Ordinal)
                ? endpoint
                : endpoint with { BaseUri = normalizedBaseUri });
        }

        return new SnapshotEndpointCatalog(local, result.DrainToImmutable());
    }
}
