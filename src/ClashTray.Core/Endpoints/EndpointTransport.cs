using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed class EndpointTransport : IDisposable
{
    private readonly string? _authorizationValue;
    private readonly X509Certificate2? _customCaCertificate;
    private readonly HttpClient _httpClient;
    private int _disposed;

    internal EndpointTransport(
        EndpointDescriptor endpoint,
        Uri baseUri,
        Uri webSocketUri,
        HttpClient httpClient,
        string? authorizationValue,
        X509Certificate2? customCaCertificate,
        bool bypassesSystemProxy,
        TimeSpan? restTimeout = null,
        TimeSpan? writeTimeout = null,
        TimeSpan? webSocketHandshakeTimeout = null)
    {
        Endpoint = endpoint;
        BaseUri = baseUri;
        WebSocketUri = webSocketUri;
        _httpClient = httpClient;
        _authorizationValue = authorizationValue;
        _customCaCertificate = customCaCertificate;
        BypassesSystemProxy = bypassesSystemProxy;
        RestTimeout = EndpointTransportPolicy.ResolveTimeout(
            restTimeout,
            nameof(restTimeout),
            EndpointTransportPolicy.DefaultRestTimeout);
        WriteTimeout = EndpointTransportPolicy.ResolveTimeout(
            writeTimeout,
            nameof(writeTimeout),
            EndpointTransportPolicy.DefaultWriteTimeout);
        WebSocketHandshakeTimeout = EndpointTransportPolicy.ResolveTimeout(
            webSocketHandshakeTimeout,
            nameof(webSocketHandshakeTimeout),
            EndpointTransportPolicy.DefaultWebSocketHandshakeTimeout);
    }

    public EndpointDescriptor Endpoint { get; }

    public Uri BaseUri { get; }

    public Uri WebSocketUri { get; }

    public bool BypassesSystemProxy { get; }

    public TimeSpan RestTimeout { get; }

    public TimeSpan WriteTimeout { get; }

    public TimeSpan WebSocketHandshakeTimeout { get; }

    public HttpClient HttpClient
    {
        get
        {
            ThrowIfDisposed();
            return _httpClient;
        }
    }

    internal MihomoApiClient CreateApiClient() =>
        new(
            HttpClient,
            BaseUri,
            string.Empty,
            restTimeout: RestTimeout,
            writeTimeout: WriteTimeout,
            webSocketHandshakeTimeout: WebSocketHandshakeTimeout,
            webSocketFactory: CreateWebSocket,
            webSocketUriBuilder: BuildWebSocketUri);

    public ClientWebSocket CreateWebSocket()
    {
        ThrowIfDisposed();
        ClientWebSocket socket = new();
        socket.Options.Proxy = null;
        if (_authorizationValue is not null)
        {
            socket.Options.SetRequestHeader("Authorization", _authorizationValue);
        }

        if (_customCaCertificate is not null)
        {
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                EndpointCertificateValidator.Validate(
                    certificate,
                    chain,
                    errors,
                    _customCaCertificate);
        }

        return socket;
    }

    public Uri BuildWebSocketUri(string path)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Uri.TryCreate(path, UriKind.Absolute, out _))
        {
            throw new ArgumentException("WebSocket paths must be relative to the endpoint.", nameof(path));
        }

        return new Uri(WebSocketUri, path.TrimStart('/'));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _httpClient.Dispose();
        _customCaCertificate?.Dispose();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
