using System.Net;
using System.Text;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeEndpointTests
{
    private sealed class StaticConnector : IEndpointSessionConnector
    {
        private SnapshotHandler? _handler;
        private int _callCount;
        private int _failTraffic;

        public TaskCompletionSource<bool> ConnectEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<HttpRequestMessage, CancellationToken, Task>? BeforeResponse { get; init; }
        public Action<EndpointId>? TransportDisposing { get; init; }
        public string History { get; init; } = "[]";
        public string? ModeOverride { get; set; }
        public string? ProxyOverride { get; set; }

        public int CallCount => Volatile.Read(ref _callCount);

        public bool FailTraffic
        {
            get => Volatile.Read(ref _failTraffic) == 1;
            set
            {
                Volatile.Write(ref _failTraffic, value ? 1 : 0);
                Volatile.Read(ref _handler)?.SetFailTraffic(value);
            }
        }

        public int ModePatchCount => Volatile.Read(ref _handler)?.ModePatchCount ?? 0;

        public int ProxySelectionCount => Volatile.Read(ref _handler)?.ProxySelectionCount ?? 0;

        public int DelayRequestCount => Volatile.Read(ref _handler)?.DelayRequestCount ?? 0;

        public int SingleConnectionCloseCount =>
            Volatile.Read(ref _handler)?.SingleConnectionCloseCount ?? 0;

        public int CloseAllConnectionsCount =>
            Volatile.Read(ref _handler)?.CloseAllConnectionsCount ?? 0;

        public int ProxyProviderRefreshCount =>
            Volatile.Read(ref _handler)?.ProxyProviderRefreshCount ?? 0;

        public int RuleProviderRefreshCount =>
            Volatile.Read(ref _handler)?.RuleProviderRefreshCount ?? 0;

        public int FakeIpCacheClearCount =>
            Volatile.Read(ref _handler)?.FakeIpCacheClearCount ?? 0;

        public int DnsCacheClearCount =>
            Volatile.Read(ref _handler)?.DnsCacheClearCount ?? 0;

        public int GeoUpdateCount =>
            Volatile.Read(ref _handler)?.GeoUpdateCount ?? 0;

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability",
            "CA2000:Dispose objects before losing scope",
            Justification = "The EndpointSession takes ownership of the transport and disposes it asynchronously.")]
        public Task<EndpointSession> ConnectAsync(
            EndpointDescriptor endpoint,
            long generation,
            long selectionRevision,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _callCount);
            ConnectEntered.TrySetResult(true);
            SnapshotHandler handler = new(this, endpoint.Id);
            handler.SetFailTraffic(Volatile.Read(ref _failTraffic) == 1);
            Volatile.Write(ref _handler, handler);
            HttpClient client = new(handler, disposeHandler: true)
            {
                BaseAddress = endpoint.BaseUri
            };
            Uri webSocketUri = new UriBuilder(endpoint.BaseUri)
            {
                Scheme = endpoint.BaseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    ? "wss"
                    : "ws"
            }.Uri;
            EndpointTransport transport = new(
                endpoint,
                endpoint.BaseUri,
                webSocketUri,
                client,
                authorizationValue: null,
                customCaCertificate: null,
                bypassesSystemProxy: true);
            return Task.FromResult(new EndpointSession(
                transport,
                EndpointCapabilityDefaults.Remote,
                generation,
                selectionRevision));
        }

        public void SetTraffic(long uploadBytes, long downloadBytes)
        {
            Volatile.Read(ref _handler)?.SetTraffic(uploadBytes, downloadBytes);
        }

        private sealed class SnapshotHandler(StaticConnector connector, EndpointId endpointId) : HttpMessageHandler
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing) { connector.TransportDisposing?.Invoke(endpointId); }
                base.Dispose(disposing);
            }

            private long _uploadBytes = 11;
            private long _downloadBytes = 12;
            private string _mode = "global";
            private int _modePatchCount;
            private string _proxy = "node";
            private int _proxySelectionCount;
            private int _delayRequestCount;
            private int _remainingConnections = 2;
            private int _singleConnectionCloseCount;
            private int _closeAllConnectionsCount;
            private int _proxyProviderRefreshCount;
            private int _ruleProviderRefreshCount;
            private int _fakeIpCacheClearCount;
            private int _dnsCacheClearCount;
            private int _geoUpdateCount;
            private int _failTraffic;

            public bool FailTraffic => Volatile.Read(ref _failTraffic) == 1;

            public int ModePatchCount => Volatile.Read(ref _modePatchCount);

            public int ProxySelectionCount => Volatile.Read(ref _proxySelectionCount);

            public int DelayRequestCount => Volatile.Read(ref _delayRequestCount);

            public int SingleConnectionCloseCount =>
                Volatile.Read(ref _singleConnectionCloseCount);

            public int CloseAllConnectionsCount =>
                Volatile.Read(ref _closeAllConnectionsCount);

            public int ProxyProviderRefreshCount =>
                Volatile.Read(ref _proxyProviderRefreshCount);

            public int RuleProviderRefreshCount =>
                Volatile.Read(ref _ruleProviderRefreshCount);

            public int FakeIpCacheClearCount =>
                Volatile.Read(ref _fakeIpCacheClearCount);

            public int DnsCacheClearCount =>
                Volatile.Read(ref _dnsCacheClearCount);

            public int GeoUpdateCount =>
                Volatile.Read(ref _geoUpdateCount);

            public void SetTraffic(long uploadBytes, long downloadBytes)
            {
                Interlocked.Exchange(ref _uploadBytes, uploadBytes);
                Interlocked.Exchange(ref _downloadBytes, downloadBytes);
            }

            public void SetFailTraffic(bool fail) => Volatile.Write(ref _failTraffic, fail ? 1 : 0);

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (connector.BeforeResponse is { } before) { await before(request, cancellationToken); }
                long uploadBytes = Interlocked.Read(ref _uploadBytes);
                long downloadBytes = Interlocked.Read(ref _downloadBytes);
                if (request.RequestUri?.AbsolutePath == "/traffic" && FailTraffic)
                {
                    throw new HttpRequestException("simulated traffic refresh failure");
                }
                if (request.Method == HttpMethod.Patch
                    && request.RequestUri?.AbsolutePath == "/configs")
                {
                    using JsonDocument payload = JsonDocument.Parse(
                        await request.Content!.ReadAsStringAsync(cancellationToken));
                    string? requestedMode = payload.RootElement
                        .GetProperty("mode")
                        .GetString();
                    if (!string.IsNullOrWhiteSpace(requestedMode))
                    {
                        Volatile.Write(ref _mode, requestedMode);
                    }

                    Interlocked.Increment(ref _modePatchCount);
                }

                if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/proxies/Auto")
                {
                    using JsonDocument payload = JsonDocument.Parse(
                        await request.Content!.ReadAsStringAsync(cancellationToken));
                    string? requestedProxy = payload.RootElement
                        .GetProperty("name")
                        .GetString();
                    if (!string.IsNullOrWhiteSpace(requestedProxy))
                    {
                        Volatile.Write(ref _proxy, requestedProxy);
                    }

                    Interlocked.Increment(ref _proxySelectionCount);
                }

                if (request.RequestUri?.AbsolutePath is "/group/Auto/delay"
                    or "/proxies/backup/delay")
                {
                    Interlocked.Increment(ref _delayRequestCount);
                }

                if (request.Method == HttpMethod.Delete
                    && request.RequestUri?.AbsolutePath == "/connections/c1")
                {
                    Volatile.Write(ref _remainingConnections, 1);
                    Interlocked.Increment(ref _singleConnectionCloseCount);
                }
                else if (request.Method == HttpMethod.Delete
                    && request.RequestUri?.AbsolutePath == "/connections")
                {
                    Volatile.Write(ref _remainingConnections, 0);
                    Interlocked.Increment(ref _closeAllConnectionsCount);
                }

                if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/providers/proxies/RemoteProxy")
                {
                    Interlocked.Increment(ref _proxyProviderRefreshCount);
                }
                else if (request.Method == HttpMethod.Put
                    && request.RequestUri?.AbsolutePath == "/providers/rules/RemoteRules")
                {
                    Interlocked.Increment(ref _ruleProviderRefreshCount);
                }

                if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/cache/fakeip/flush")
                {
                    Interlocked.Increment(ref _fakeIpCacheClearCount);
                }
                else if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/cache/dns/flush")
                {
                    Interlocked.Increment(ref _dnsCacheClearCount);
                }
                else if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath == "/configs/geo")
                {
                    Interlocked.Increment(ref _geoUpdateCount);
                }

                int remainingConnections = Volatile.Read(ref _remainingConnections);
                string body = request.RequestUri?.AbsolutePath switch
                {
                    "/configs" => "{\"mode\":\""
                        + (connector.ModeOverride ?? Volatile.Read(ref _mode))
                        + "\",\"tun\":{\"enable\":false}}",
                    "/proxies" => "{\"proxies\":{\"Auto\":{\"type\":\"Selector\",\"now\":\""
                        + (connector.ProxyOverride ?? Volatile.Read(ref _proxy))
                        + "\",\"all\":[\"node\",\"backup\"]},\"node\":{\"type\":\"Direct\"},\"backup\":{\"type\":\"Direct\"}}}",
                    "/proxies/backup/delay" => """{"delay":123}""",
                    "/group/Auto/delay" => """{"node":123,"backup":456}""",
                    "/traffic" => $$"""{"upTotal":{{uploadBytes}},"downTotal":{{downloadBytes}},"up":1,"down":2}"""
                        + "\n",
                    "/memory" => """{"inuse":22}"""
                        + "\n",
                    "/connections" when remainingConnections == 2 => """{"connections":[{"id":"c1","metadata":{"network":"tcp","sourceIP":"10.0.0.2","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":1,"download":2,"start":"2026-09-15T00:00:00Z"},{"id":"c2","metadata":{"network":"tcp","sourceIP":"10.0.0.3","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":3,"download":4,"start":"2026-09-15T00:00:01Z"}]}""",
                    "/connections" when remainingConnections == 1 => """{"connections":[{"id":"c2","metadata":{"network":"tcp","sourceIP":"10.0.0.3","destinationIP":"example.test"},"chains":["Auto"],"rule":"MATCH","upload":3,"download":4,"start":"2026-09-15T00:00:01Z"}]}""",
                    "/connections" => """{"connections":[]}""",
                    "/rules" => """{"rules":[]}""",
                    "/providers/proxies" => """{"providers":{}}""",
                    "/providers/rules" => """{"providers":{}}""",
                    "/logs" => connector.History,
                    _ => "{}"
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
        }
    }

    private sealed class BlockingConnector : IEndpointSessionConnector
    {
        public TaskCompletionSource<bool> ConnectEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<EndpointSession> ConnectAsync(
            EndpointDescriptor endpoint,
            long generation,
            long selectionRevision,
            CancellationToken cancellationToken)
        {
            ConnectEntered.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("The blocking connector unexpectedly completed.");
        }
    }

    private sealed class BlockingMutationHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<bool> _releaseMutation = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> MutationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseMutation() => _releaseMutation.TrySetResult(true);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? path = request.RequestUri?.AbsolutePath;
            if (request.Method == HttpMethod.Patch
                && path == "/configs"
                && !MutationEntered.Task.IsCompleted)
            {
                MutationEntered.TrySetResult(true);
                await _releaseMutation.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NoContent)
                {
                    Content = new StringContent(string.Empty)
                };
            }

            string body = path switch
            {
                "/version" => """{"version":"v1.19.30"}""",
                "/configs" => """{"mode":"direct","tun":{"enable":false}}""",
                "/traffic" => """{"upTotal":0,"downTotal":0,"up":0,"down":0}""",
                "/memory" => """{"inuse":0}""",
                "/connections" => """{"connections":[]}""",
                "/rules" => """{"rules":[]}""",
                "/providers/proxies" => """{"providers":{}}""",
                "/providers/rules" => """{"providers":{}}""",
                _ => "{}"
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
        }
    }
}
