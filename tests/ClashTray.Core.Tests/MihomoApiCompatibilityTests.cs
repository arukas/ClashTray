using System.Net;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed partial class MihomoApiCompatibilityTests
{
    [TestMethod]
    public async Task ControllerHttpClientLetsPerRequestBudgetSurfaceTimeoutException()
    {
        using HttpClient policyClient = EndpointTransportPolicy.CreateControllerHttpClient();
        Assert.AreEqual(Timeout.InfiniteTimeSpan, policyClient.Timeout);

        // With no hidden HttpClient timeout racing the per-request budget, a hanging
        // controller surfaces the typed TimeoutException instead of a raw cancellation.
        using HangingHandler handler = new();
        using HttpClient hangingClient = new(handler) { Timeout = policyClient.Timeout };
        MihomoApiClient api = new(
            hangingClient,
            new Uri("http://127.0.0.1:9090/"),
            "test-secret",
            restTimeout: TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => api.GetAsync("/version"));
    }

    [TestMethod]
    [DataRow("test-secret", "Bearer test-secret")]
    [DataRow("", null)]
    public async Task FakeIpCacheFlushUsesPostAndOptionalAuthentication(string secret, string? expectedAuthorization)
    {
        using RecordingHandler handler = new RecordingHandler();
        using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), secret);

        using JsonDocument response = await api.ClearFakeIpCacheAsync();

        Assert.AreEqual(HttpMethod.Post, handler.Method);
        Assert.AreEqual("/cache/fakeip/flush", handler.PathAndQuery);
        Assert.AreEqual(expectedAuthorization, handler.Authorization);
    }

    [TestMethod]
    public async Task NullPayloadOmitsOnlyPostBody()
    {
        using RecordingHandler handler = new();
        using HttpClient client = new(handler, disposeHandler: false);
        MihomoApiClient api = new(client, new Uri("http://127.0.0.1:9090/"), string.Empty);

        using JsonDocument post = await api.PostAsync("/test");
        Assert.IsNull(handler.Body);
        using JsonDocument put = await api.PutAsync("/test", null!);
        Assert.AreEqual("null", handler.Body);
        using JsonDocument patch = await api.PatchAsync("/test", null!);
        Assert.AreEqual("null", handler.Body);
        using JsonDocument populated = await api.PostAsync("/test", new { Value = 1 });
        Assert.AreEqual("{\"value\":1}", handler.Body);
    }

    [TestMethod]
    public async Task TunPatchAcceptsNoContentResponse()
    {
        using RecordingHandler handler = new RecordingHandler();
        using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
        MihomoApiClient api = new MihomoApiClient(
            httpClient,
            new Uri("http://127.0.0.1:9090/"),
            string.Empty);

        using JsonDocument response = await api.SetTunAsync(true);

        Assert.AreEqual(HttpMethod.Patch, handler.Method);
        Assert.AreEqual("/configs", handler.PathAndQuery);
        Assert.AreEqual(JsonValueKind.Object, response.RootElement.ValueKind);
    }

    [TestMethod]
    public void WebSocketUriPreservesQueryParameters()
    {
        using RecordingHandler websocketHandler = new RecordingHandler();
        using HttpClient websocketClient = new HttpClient(websocketHandler, disposeHandler: false);
        MihomoApiClient api = new MihomoApiClient(
            websocketClient,
            new Uri("http://127.0.0.1:9090/"),
            "test-secret");

        Uri uri = api.BuildWebSocketUri("/logs?level=debug&format=structured");

        Assert.AreEqual("ws", uri.Scheme);
        Assert.AreEqual("127.0.0.1", uri.Host);
        Assert.AreEqual(9090, uri.Port);
        Assert.AreEqual("/logs?level=debug&format=structured", uri.PathAndQuery);
    }

    [TestMethod]
    public async Task ControllerPathsCannotEscapeConfiguredOrigin()
    {
        using RecordingHandler handler = new RecordingHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(
            httpClient,
            new Uri("https://controller.example.test/"),
            "test-secret");

        Assert.ThrowsExactly<ArgumentException>(() => api.BuildWebSocketUri("https://other.example.test/logs"));
        Assert.ThrowsExactly<ArgumentException>(() => api.BuildWebSocketUri("//other.example.test/logs"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => api.GetAsync("https://other.example.test/version"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => api.GetAsync("/\\other.example.test/version"));
    }

    [TestMethod]
    [DataRow("GET")]
    [DataRow("POST")]
    [DataRow("PUT")]
    [DataRow("PATCH")]
    [DataRow("DELETE")]
    public async Task EveryRestVerbStopsReadingAtTheFirstExcessByte(string verb)
    {
        foreach (int limit in new[] { 1, 47, 256 })
        {
            using ChunkedStream stream = new(new byte[4096], 127, holdOpen: false);
            using StreamingHandler handler = new(stream);
            using HttpClient client = new(handler, disposeHandler: false);
            MihomoApiClient api = new(client, new Uri("http://127.0.0.1:9090/"), "", maxJsonResponseBytes: limit);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () =>
            {
                if (verb == "DELETE")
                {
                    await api.DeleteAsync("/test");
                    return;
                }
                using JsonDocument response = await (verb switch
                {
                    "GET" => api.GetAsync("/test"),
                    "POST" => api.PostAsync("/test"),
                    "PUT" => api.PutAsync("/test", new { }),
                    "PATCH" => api.PatchAsync("/test", new { }),
                    _ => throw new ArgumentOutOfRangeException(nameof(verb))
                });
            });
            Assert.AreEqual(limit + 1L, stream.Position, $"{verb}, limit={limit}");
        }
    }

    [TestMethod]
    public async Task ApiRejectsOversizedJsonResponse()
    {
        using OversizedResponseHandler oversizedHandler = new OversizedResponseHandler();
        using HttpClient oversizedClient = new HttpClient(oversizedHandler, disposeHandler: false);
        MihomoApiClient api = new MihomoApiClient(
            oversizedClient,
            new Uri("http://127.0.0.1:9090/"),
            "test-secret");

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => api.GetVersionAsync());
    }

    [TestMethod]
    public async Task ReadRequestUsesConfiguredTimeoutBudget()
    {
        using BlockingHandler handler = new BlockingHandler();
        using HttpClient httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        MihomoApiClient api = new MihomoApiClient(
            httpClient,
            new Uri("http://127.0.0.1:9090/"),
            string.Empty,
            restTimeout: TimeSpan.FromMilliseconds(80));

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => api.GetVersionAsync());
        Assert.IsTrue(handler.CancellationObserved);
    }

    [TestMethod]
    public async Task WriteRequestUsesSeparateConfiguredTimeoutBudget()
    {
        using BlockingHandler handler = new BlockingHandler();
        using HttpClient httpClient = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        MihomoApiClient api = new MihomoApiClient(
            httpClient,
            new Uri("http://127.0.0.1:9090/"),
            string.Empty,
            writeTimeout: TimeSpan.FromMilliseconds(80));

        await Assert.ThrowsExactlyAsync<TimeoutException>(() => api.SetModeAsync(ProxyMode.Rule));
        Assert.IsTrue(handler.CancellationObserved);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? PathAndQuery { get; private set; }

        public string? Authorization { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            PathAndQuery = request.RequestUri?.PathAndQuery;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent)
            {
                Content = new StringContent(string.Empty)
            };
        }
    }

    private sealed class OversizedResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[MihomoApiClient.DefaultMaxJsonResponseBytes + 1])
            });
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        public bool CancellationObserved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                CancellationObserved = true;
                throw;
            }

            throw new InvalidOperationException("The blocking handler should not complete normally.");
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
