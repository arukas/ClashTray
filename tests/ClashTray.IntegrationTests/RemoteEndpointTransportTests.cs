using ClashTray.Testing;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class RemoteEndpointTransportTests
{
    [TestMethod]
    [TestCategory("RequiresTls")]
    public async Task CustomCaTransportUsesTheSameAuthorizationForRestAndWss()
    {
        await using LocalControllerFixture fixture = await LocalControllerFixture.StartAsync();
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("loopback"),
            "Loopback controller",
            fixture.BaseUri) with
        {
            Security = EndpointTransportSecurity.HttpsCustomCertificate
        };

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions("loopback-secret", fixture.CertificateAuthority));
        MihomoApiClient api = new(
            transport.HttpClient,
            transport.BaseUri,
            string.Empty,
            webSocketFactory: transport.CreateWebSocket,
            webSocketUriBuilder: transport.BuildWebSocketUri);

        using JsonDocument version = await api.GetVersionAsync();
        Assert.AreEqual("v1.19.30-test", version.RootElement.GetProperty("version").GetString());

        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        using ClientWebSocket socket = await api.ConnectWebSocketAsync("/logs", timeout.Token);
        byte[] buffer = new byte[1024];
        WebSocketReceiveResult received = await socket.ReceiveAsync(buffer, timeout.Token);
        string message = Encoding.UTF8.GetString(buffer, 0, received.Count);

        Assert.AreEqual(WebSocketMessageType.Text, received.MessageType);
        StringAssert.Contains(message, "loopback-log", StringComparison.Ordinal);
        Assert.AreEqual("Bearer loopback-secret", fixture.RestAuthorization);
        Assert.AreEqual("Bearer loopback-secret", fixture.WebSocketAuthorization);
    }

    [TestMethod]
    [TestCategory("RequiresTls")]
    public async Task WrongCustomCaIsRejectedByTheLiveRestConnection()
    {
        await using LocalControllerFixture fixture = await LocalControllerFixture.StartAsync();
        // A missing SSPI capability must not pass the negative TLS test.
        EndpointDescriptor validEndpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new EndpointId("valid-control"), "TLS control", fixture.BaseUri) with
        { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using (EndpointTransport valid = EndpointTransportFactory.Create(validEndpoint, new EndpointTransportOptions("loopback-secret", fixture.CertificateAuthority)))
        {
            using HttpResponseMessage response = await valid.HttpClient.GetAsync(new Uri(fixture.BaseUri, "version"));
            response.EnsureSuccessStatusCode();
        }
        using X509Certificate2 wrongCa = LocalControllerFixture.CreateCertificateAuthority("Wrong ClashTray Test CA");
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("loopback"),
            "Loopback controller",
            fixture.BaseUri) with
        {
            Security = EndpointTransportSecurity.HttpsCustomCertificate
        };

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions("loopback-secret", wrongCa));
        MihomoApiClient api = new(
            transport.HttpClient,
            transport.BaseUri,
            string.Empty,
            webSocketFactory: transport.CreateWebSocket,
            webSocketUriBuilder: transport.BuildWebSocketUri);

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => api.GetVersionAsync());
    }

    [TestMethod]
    [TestCategory("RequiresTls")]
    public async Task LiveLoopbackControllerCompletesConnectorAndSessionManagerHandshake()
    {
        await using LocalControllerFixture fixture = await LocalControllerFixture.StartAsync();
        string root = Path.Combine(
            Path.GetTempPath(),
            "ClashTrayIntegrationTests",
            Guid.NewGuid().ToString("N"));
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();

        try
        {
            EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("loopback"),
                "Loopback controller",
                fixture.BaseUri) with
            {
                Security = EndpointTransportSecurity.HttpsCustomCertificate
            };
            EndpointRecord record = new(endpoint, SecretReference: "loopback-secret");
            EndpointSecretStore secretStore = new(paths);
            EndpointCertificateStore certificateStore = new(paths);
            await secretStore.SetAsync("loopback-secret", "loopback-secret-value");
            await certificateStore.SetAsync(
                "loopback-ca",
                fixture.CertificateAuthority.Export(X509ContentType.Cert));
            record = record with { CertificateReference = "loopback-ca" };

            EndpointTransportOptionsResolver optionsResolver = new(secretStore, certificateStore);
            MihomoEndpointSessionConnector connector = new(
                (id, _) => Task.FromResult<EndpointRecord?>(id == endpoint.Id ? record : null),
                optionsResolver);
            await using EndpointSessionManager manager = new(
                ControllerEndpointFactory.CreateLocal(9090),
                connector,
                new EndpointSessionBackoffPolicy([TimeSpan.FromMilliseconds(1)], TimeSpan.Zero));

            EndpointSession? session = await manager.SelectAsync(endpoint);

            Assert.IsNotNull(session);
            Assert.AreEqual(EndpointSessionState.Connected, manager.Status.State);
            Assert.AreEqual("v1.19.30-test", session.Handshake.Version);
            Assert.AreEqual(EndpointCapabilityDefaults.Remote, session.Capabilities);
            Assert.AreEqual("Bearer loopback-secret-value", fixture.RestAuthorization);
            Assert.AreEqual(endpoint.Id, session.Endpoint.Id);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [DataRow(2000, 1)]
    [DataRow(2049, 2)]
    [DataRow(2050, 3600)]
    public void LoopbackLeafValidityFollowsItsIssuerAcrossClockChanges(int year, int seconds)
    {
        DateTimeOffset start = new(year, 12, 31, 23, 59, 59, TimeSpan.Zero);
        using X509Certificate2 ca = LocalControllerFixture.CreateCertificateAuthority("Validity test",
            start, start.AddSeconds(seconds));
        using X509Certificate2 leaf = LocalControllerFixture.CreateServerCertificate(ca);
        Assert.IsTrue(ca.NotBefore <= leaf.NotBefore && leaf.NotBefore < leaf.NotAfter && leaf.NotAfter <= ca.NotAfter);
    }

    private sealed class LocalControllerFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly X509Certificate2 _serverCertificate;

        private LocalControllerFixture(
            WebApplication app,
            X509Certificate2 certificateAuthority,
            X509Certificate2 serverCertificate)
        {
            _app = app;
            CertificateAuthority = certificateAuthority;
            _serverCertificate = serverCertificate;
            BaseUri = new Uri(app.Urls.Single());
        }

        public Uri BaseUri { get; }

        public X509Certificate2 CertificateAuthority { get; }

        public string? RestAuthorization { get; private set; }

        public string? WebSocketAuthorization { get; private set; }

        public static async Task<LocalControllerFixture> StartAsync()
        {
            X509Certificate2 certificateAuthority = CreateCertificateAuthority("ClashTray Integration CA");
            X509Certificate2 serverCertificate = CreateServerCertificate(certificateAuthority);
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(LocalControllerFixture).Assembly.GetName().Name,
                EnvironmentName = "Testing"
            });
            builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listenOptions => listenOptions.UseHttps(serverCertificate)));

            WebApplication app = builder.Build();
            LocalControllerFixture? fixture = null;
            app.MapGet(
                "/version",
                (HttpContext context) =>
                {
                    fixture!.RestAuthorization = context.Request.Headers.Authorization.ToString();
                    return Results.Json(new { version = "v1.19.30-test" });
                });
            app.UseWebSockets();
            app.Map(
                "/logs",
                async context =>
                {
                    fixture!.WebSocketAuthorization = context.Request.Headers.Authorization.ToString();
                    if (!context.WebSockets.IsWebSocketRequest)
                    {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }

                    using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
                    byte[] payload = Encoding.UTF8.GetBytes("{\"message\":\"loopback-log\"}\n");
                    await socket.SendAsync(
                        payload,
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        context.RequestAborted);
                });

            await app.StartAsync();
            fixture = new LocalControllerFixture(app, certificateAuthority, serverCertificate);
            return fixture;
        }

        public static X509Certificate2 CreateCertificateAuthority(string subject, DateTimeOffset? start = null, DateTimeOffset? end = null) =>
            TestCertificateAuthority.Create($"CN={subject}", start: start ?? DateTimeOffset.UtcNow.AddMinutes(-5), end: end);

        public static X509Certificate2 CreateServerCertificate(X509Certificate2 certificateAuthority)
        {
            using RSA key = RSA.Create(2048);
            CertificateRequest request = new(
                "CN=localhost",
                key,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder names = new();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")],
                critical: true));
            using X509Certificate2 certificate = TestCertificateAuthority.Issue(request, certificateAuthority, RandomNumberGenerator.GetBytes(16));
            using X509Certificate2 certificateWithKey = certificate.CopyWithPrivateKey(key);
            return X509CertificateLoader.LoadPkcs12(
                certificateWithKey.Export(X509ContentType.Pfx),
                string.Empty,
                X509KeyStorageFlags.UserKeySet);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _serverCertificate.Dispose();
            CertificateAuthority.Dispose();
        }
    }
}
