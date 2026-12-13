using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record EndpointTransportOptions(
    string Secret = "",
    X509Certificate2? CustomCaCertificate = null,
    TimeSpan? RestTimeout = null,
    TimeSpan? WriteTimeout = null,
    TimeSpan? WebSocketHandshakeTimeout = null);

public static class EndpointTransportFactory
{
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The handler ownership is transferred to HttpClient, which is then owned by EndpointTransport.")]
    public static EndpointTransport Create(
        EndpointDescriptor endpoint,
        EndpointTransportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        options ??= new EndpointTransportOptions();
        ArgumentNullException.ThrowIfNull(options.Secret);

        if (endpoint.Kind != EndpointKind.Remote)
        {
            throw new ArgumentException("Endpoint transport factory accepts remote endpoints only.", nameof(endpoint));
        }

        EndpointDescriptorValidator.ValidateForActiveSession(endpoint);
        Uri baseUri = EndpointUriNormalizer.NormalizeBaseUri(
            endpoint.BaseUri,
            endpoint.Security == EndpointTransportSecurity.HttpExplicitlyConfirmed);
        ValidateSecurity(endpoint.Security, baseUri, options.CustomCaCertificate);
        TimeSpan restTimeout = EndpointTransportPolicy.ResolveTimeout(
            options.RestTimeout,
            nameof(options.RestTimeout),
            EndpointTransportPolicy.DefaultRestTimeout);
        TimeSpan writeTimeout = EndpointTransportPolicy.ResolveTimeout(
            options.WriteTimeout,
            nameof(options.WriteTimeout),
            EndpointTransportPolicy.DefaultWriteTimeout);
        TimeSpan webSocketHandshakeTimeout = EndpointTransportPolicy.ResolveTimeout(
            options.WebSocketHandshakeTimeout,
            nameof(options.WebSocketHandshakeTimeout),
            EndpointTransportPolicy.DefaultWebSocketHandshakeTimeout);

        Uri webSocketUri = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? "wss"
                : "ws"
        }.Uri;

        X509Certificate2? customCaCertificate = CloneCustomCaCertificate(options.CustomCaCertificate);
        HttpClientHandler handler = new();
        handler.UseProxy = false;
        handler.CheckCertificateRevocationList = true;
        HttpClient? httpClient = null;
        try
        {
            if (customCaCertificate is not null)
            {
                handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
                    EndpointCertificateValidator.Validate(
                        certificate,
                        chain,
                        errors,
                        customCaCertificate);
            }

            httpClient = new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = baseUri,
                // Request budgets are applied by MihomoApiClient so reads, writes, and
                // response bodies share one cancellation policy. Avoid a second hidden
                // HttpClient timeout racing that policy.
                Timeout = Timeout.InfiniteTimeSpan
            };

            string? authorizationValue = null;
            if (options.Secret.Length > 0)
            {
                AuthenticationHeaderValue authorization = new("Bearer", options.Secret);
                authorizationValue = authorization.ToString();
                httpClient.DefaultRequestHeaders.Authorization = authorization;
            }

            return new EndpointTransport(
                endpoint,
                baseUri,
                webSocketUri,
                httpClient,
                authorizationValue,
                customCaCertificate,
                bypassesSystemProxy: !handler.UseProxy,
                restTimeout,
                writeTimeout,
                webSocketHandshakeTimeout);
        }
        catch
        {
            httpClient?.Dispose();
            if (httpClient is null)
            {
                handler.Dispose();
            }

            customCaCertificate?.Dispose();
            throw;
        }
    }

    private static void ValidateSecurity(
        EndpointTransportSecurity security,
        Uri baseUri,
        X509Certificate2? customCaCertificate)
    {
        bool isHttps = baseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        EndpointTransportSecurity normalizedSecurity = isHttps
            ? EndpointTransportSecurity.HttpsSystemTrust
            : EndpointTransportSecurity.HttpExplicitlyConfirmed;

        if (security == EndpointTransportSecurity.HttpsCustomCertificate)
        {
            if (!isHttps)
            {
                throw new InvalidOperationException("Custom endpoint certificates require HTTPS.");
            }

            if (customCaCertificate is null)
            {
                throw new InvalidOperationException("A custom CA certificate is required for this endpoint.");
            }

            if (!IsCertificateAuthority(customCaCertificate))
            {
                throw new InvalidOperationException("The custom endpoint certificate must be a CA certificate.");
            }

            return;
        }

        if (security != normalizedSecurity)
        {
            throw new InvalidOperationException("Endpoint transport security does not match its URI.");
        }

        if (customCaCertificate is not null)
        {
            throw new InvalidOperationException("A custom CA certificate is only valid with custom HTTPS trust.");
        }
    }

    private static X509Certificate2? CloneCustomCaCertificate(X509Certificate2? certificate)
    {
        if (certificate is null)
        {
            return null;
        }

        byte[] encoded = certificate.Export(X509ContentType.Cert);
        return X509CertificateLoader.LoadCertificate(encoded);
    }

    private static bool IsCertificateAuthority(X509Certificate2 certificate) =>
        certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .Any(extension => extension.CertificateAuthority)
        && certificate.Extensions
            .OfType<X509KeyUsageExtension>()
            .All(extension => (extension.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0);
}
