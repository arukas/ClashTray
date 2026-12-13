using ClashTray.Testing;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class EndpointTransportFactoryTests
{
    [TestMethod]
    public async Task BothProtocolsStayOnTheValidatedOriginBeforeDispatch()
    {
        foreach (bool secure in new[] { false, true })
        {
            foreach (string host in new[] { "LAB.example.test", "192.0.2.1", "[2001:db8::1]" })
            {
                foreach (int port in new[] { 80, 443, 9090 })
                {
                    Uri origin = new($"{(secure ? "https" : "http")}://{host}:{port}/");
                    EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new EndpointId("lab"), "Lab", origin, true);
                    foreach (EndpointTransportSecurity security in Enum.GetValues<EndpointTransportSecurity>())
                    {
                        bool valid = secure
                            ? security is EndpointTransportSecurity.HttpsSystemTrust or EndpointTransportSecurity.HttpsCustomCertificate
                            : security == EndpointTransportSecurity.HttpExplicitlyConfirmed;
                        EndpointDescriptor descriptor = endpoint with { Security = security };
                        if (valid)
                        {
                            EndpointDescriptorValidator.ValidateForActiveSession(descriptor);
                        }
                        else if (!secure)
                        {
                            Assert.ThrowsExactly<InvalidOperationException>(() => EndpointDescriptorValidator.ValidateForActiveSession(descriptor));
                        }
                        else
                        {
                            Assert.ThrowsExactly<ArgumentException>(() => EndpointDescriptorValidator.ValidateForActiveSession(descriptor));
                        }
                    }

                    using EndpointTransport transport = EndpointTransportFactory.Create(endpoint);
                    using OriginRecorder recorder = new OriginRecorder();
                    using HttpClient client = new(recorder);
                    MihomoApiClient api = new(client, transport.BaseUri, "", webSocketFactory: transport.CreateWebSocket,
                        webSocketUriBuilder: transport.BuildWebSocketUri);
                    using ClientWebSocket socket = api.CreateWebSocket();
                    Assert.IsNull(socket.Options.Proxy);
                    Assert.IsTrue(transport.BypassesSystemProxy);
                    Assert.AreEqual(origin, transport.HttpClient.BaseAddress);
                    foreach (string path in new[] { "logs", "/logs?level=debug", "proxies/a%2Fb" })
                    {
                        using System.Text.Json.JsonDocument response = await api.GetAsync(path);
                        Assert.AreEqual(new Uri(origin, path), recorder.Last);
                        Assert.AreEqual(new Uri($"{(secure ? "wss" : "ws")}://{host}:{port}/{path.TrimStart('/')}"),
                            api.BuildWebSocketUri(path));
                    }

                    recorder.Last = null;
                    foreach (string prefix in new[] { "//", @"/\", @"\\", "https://", "http://", "wss://" })
                    {
                        string invalid = prefix + "other.example.test/logs";
                        Assert.ThrowsExactly<ArgumentException>(() => api.BuildWebSocketUri(invalid));
                        await Assert.ThrowsExactlyAsync<ArgumentException>(() => api.GetAsync(invalid));
                        await Assert.ThrowsExactlyAsync<ArgumentException>(() => api.DeleteAsync(invalid));
                        Assert.IsNull(recorder.Last);
                    }
                }
            }
        }
    }

    private sealed class OriginRecorder : HttpMessageHandler
    {
        internal Uri? Last { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent("{}") });
        }
    }

    [TestMethod]
    public void IndependentTimeoutOverridesCannotDisableAnotherBudget()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new EndpointId("lab"), "Lab", new Uri("https://lab.test"));
        TimeSpan?[] values = [null, TimeSpan.FromSeconds(1), TimeSpan.Zero, Timeout.InfiniteTimeSpan];
        foreach (TimeSpan? read in values)
        {
            foreach (TimeSpan? write in values)
            {
                foreach (TimeSpan? handshake in values)
                {
                    EndpointTransportOptions options = new(RestTimeout: read, WriteTimeout: write, WebSocketHandshakeTimeout: handshake);
                    if (read <= TimeSpan.Zero || write <= TimeSpan.Zero || handshake <= TimeSpan.Zero)
                    {
                        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => EndpointTransportFactory.Create(endpoint, options));
                        continue;
                    }
                    using EndpointTransport transport = EndpointTransportFactory.Create(endpoint, options);
                    Assert.AreEqual(read ?? TimeSpan.FromSeconds(10), transport.RestTimeout);
                    Assert.AreEqual(write ?? TimeSpan.FromSeconds(15), transport.WriteTimeout);
                    Assert.AreEqual(handshake ?? TimeSpan.FromSeconds(10), transport.WebSocketHandshakeTimeout);
                    Assert.AreEqual(Timeout.InfiniteTimeSpan, transport.HttpClient.Timeout);
                }
            }
        }
    }

    [TestMethod]
    public void OnlySigningRootsAndMatchingLeavesPassTheSocketTrustPolicy()
    {
        using X509Certificate2 issuer = CreateCaCertificate("Issuer");
        using X509Certificate2 leaf = CreateServerCertificate(issuer, "lab.test");
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new EndpointId("lab"), "Lab", new Uri("https://lab.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        foreach (X509KeyUsageFlags usage in new[] { X509KeyUsageFlags.DigitalSignature, X509KeyUsageFlags.CrlSign,
            X509KeyUsageFlags.KeyCertSign, X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.DigitalSignature })
        {
            using X509Certificate2 other = CreateCertificateAuthority("Other", usage);
            if (!usage.HasFlag(X509KeyUsageFlags.KeyCertSign))
            {
                Assert.ThrowsExactly<InvalidOperationException>(() => EndpointTransportFactory.Create(endpoint, new(CustomCaCertificate: other)));
                continue;
            }
            foreach (X509Certificate2 root in new[] { issuer, other })
            {
                using EndpointTransport transport = EndpointTransportFactory.Create(endpoint, new(CustomCaCertificate: root));
                MihomoApiClient api = new(transport.HttpClient, transport.BaseUri, "", webSocketFactory: transport.CreateWebSocket);
                using ClientWebSocket socket = api.CreateWebSocket();
                RemoteCertificateValidationCallback? validate = socket.Options.RemoteCertificateValidationCallback;
                Assert.IsNotNull(validate);
                for (int mask = 0; mask < 8; mask++)
                {
                    SslPolicyErrors errors = (SslPolicyErrors)mask;
                    bool expected = root == issuer && errors is SslPolicyErrors.None or SslPolicyErrors.RemoteCertificateChainErrors;
                    Assert.AreEqual(expected, validate(socket, leaf, null, errors), $"{root.Subject} {errors}");
                }
            }
        }
    }

    [TestMethod]
    public void HttpsTransportSharesNormalizedOriginAndBearerAuthorization()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("HTTPS://Mihomo.Example.Test:443"));

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions("test-secret"));

        Assert.AreEqual("https://mihomo.example.test/", transport.BaseUri.AbsoluteUri);
        Assert.AreEqual("wss://mihomo.example.test/", transport.WebSocketUri.AbsoluteUri);
        Assert.AreEqual("Bearer", transport.HttpClient.DefaultRequestHeaders.Authorization?.Scheme);
        Assert.AreEqual("test-secret", transport.HttpClient.DefaultRequestHeaders.Authorization?.Parameter);
        Assert.IsTrue(transport.BypassesSystemProxy);
        Assert.AreEqual(
            "wss://mihomo.example.test/logs?level=debug",
            transport.BuildWebSocketUri("/logs?level=debug").AbsoluteUri);

        using ClientWebSocket socket = transport.CreateWebSocket();
        Assert.AreEqual(WebSocketState.None, socket.State);
        Assert.IsNull(socket.Options.Proxy);
    }

    [TestMethod]
    public void TransportUsesDocumentedTimeoutPolicyAndDisablesHiddenHttpTimeout()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://mihomo.example.test"));
        TimeSpan restTimeout = TimeSpan.FromSeconds(7);
        TimeSpan writeTimeout = TimeSpan.FromSeconds(11);
        TimeSpan webSocketTimeout = TimeSpan.FromSeconds(9);

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions(
                RestTimeout: restTimeout,
                WriteTimeout: writeTimeout,
                WebSocketHandshakeTimeout: webSocketTimeout));

        Assert.AreEqual(restTimeout, transport.RestTimeout);
        Assert.AreEqual(writeTimeout, transport.WriteTimeout);
        Assert.AreEqual(webSocketTimeout, transport.WebSocketHandshakeTimeout);
        Assert.AreEqual(Timeout.InfiniteTimeSpan, transport.HttpClient.Timeout);
    }

    [TestMethod]
    public void TransportRejectsNonPositiveTimeouts()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://mihomo.example.test"));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions(RestTimeout: TimeSpan.Zero)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions(WriteTimeout: Timeout.InfiniteTimeSpan)));
    }

    [TestMethod]
    public void ApiClientUsesEndpointTransportForWebSocketPolicy()
    {
        using X509Certificate2 ca = CreateCaCertificate("ClashTray WebSocket CA");
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("private"),
                "Private",
                new Uri("https://controller.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions("websocket-secret", ca));
        MihomoApiClient api = new(
            transport.HttpClient,
            transport.BaseUri,
            string.Empty,
            webSocketFactory: transport.CreateWebSocket,
            webSocketUriBuilder: transport.BuildWebSocketUri);

        using ClientWebSocket socket = api.CreateWebSocket();

        Assert.IsNull(socket.Options.Proxy);
        Assert.IsNotNull(socket.Options.RemoteCertificateValidationCallback);
        Assert.AreEqual(
            "wss://controller.example.test/logs",
            api.BuildWebSocketUri("/logs").AbsoluteUri);
    }

    [TestMethod]
    public void ExplicitHttpTransportUsesWsAtControllerOrigin()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("lab"),
            "Lab",
            new Uri("http://mihomo.example.test"),
            allowExplicitHttp: true);

        using EndpointTransport transport = EndpointTransportFactory.Create(endpoint);

        Assert.AreEqual(EndpointTransportSecurity.HttpExplicitlyConfirmed, endpoint.Security);
        Assert.AreEqual("http://mihomo.example.test/", transport.BaseUri.AbsoluteUri);
        Assert.AreEqual("ws://mihomo.example.test/", transport.WebSocketUri.AbsoluteUri);
        Assert.IsTrue(transport.BypassesSystemProxy);
        Assert.AreEqual(
            "ws://mihomo.example.test/logs",
            transport.BuildWebSocketUri("logs").AbsoluteUri);
    }

    [TestMethod]
    public void CustomCaTransportRequiresCaAndConfiguresBothTransports()
    {
        using X509Certificate2 ca = CreateCaCertificate("ClashTray Test CA");
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("private"),
                "Private",
                new Uri("https://controller.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };

        using EndpointTransport transport = EndpointTransportFactory.Create(
            endpoint,
            new EndpointTransportOptions(CustomCaCertificate: ca));
        using ClientWebSocket socket = transport.CreateWebSocket();
        using X509Certificate2 invalidUsageCa = CreateCertificateAuthority(
            "ClashTray Invalid Usage CA",
            X509KeyUsageFlags.DigitalSignature);

        Assert.AreEqual("https://controller.example.test/", transport.BaseUri.AbsoluteUri);
        Assert.AreEqual("wss://controller.example.test/", transport.WebSocketUri.AbsoluteUri);
        Assert.ThrowsExactly<InvalidOperationException>(
            () => EndpointTransportFactory.Create(endpoint));
        Assert.ThrowsExactly<InvalidOperationException>(
            () => EndpointTransportFactory.Create(
                endpoint,
                new EndpointTransportOptions(CustomCaCertificate: invalidUsageCa)));
        Assert.AreEqual(WebSocketState.None, socket.State);
    }

    [TestMethod]
    public void FactoryRejectsLocalAndMismatchedTransportSecurity()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => EndpointTransportFactory.Create(ControllerEndpointFactory.CreateLocal(9090)));

        EndpointDescriptor httpsEndpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("secure"),
            "Secure",
            new Uri("https://controller.example.test"));
        using X509Certificate2 ca = CreateCaCertificate("ClashTray Test CA");
        Assert.ThrowsExactly<InvalidOperationException>(() => EndpointTransportFactory.Create(
            httpsEndpoint,
            new EndpointTransportOptions(CustomCaCertificate: ca)));

        EndpointDescriptor httpWithWrongSecurity = httpsEndpoint with
        {
            BaseUri = new Uri("http://controller.example.test/"),
            Security = EndpointTransportSecurity.HttpsSystemTrust
        };
        Assert.ThrowsExactly<InvalidOperationException>(
            () => EndpointTransportFactory.Create(httpWithWrongSecurity));
    }

    [TestMethod]
    public void CustomCaValidatorAcceptsTrustedChainAndRejectsWrongOrMismatchedCertificates()
    {
        using X509Certificate2 ca = CreateCaCertificate("ClashTray Test CA");
        using X509Certificate2 server = CreateServerCertificate(ca, "controller.example.test");
        using X509Certificate2 wrongCa = CreateCaCertificate("Wrong CA");

        Assert.IsTrue(EndpointCertificateValidator.Validate(
            server,
            chain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            ca));
        Assert.IsFalse(EndpointCertificateValidator.Validate(
            server,
            chain: null,
            SslPolicyErrors.RemoteCertificateChainErrors,
            wrongCa));
        Assert.IsFalse(EndpointCertificateValidator.Validate(
            server,
            chain: null,
            SslPolicyErrors.None,
            wrongCa));
        Assert.IsTrue(EndpointCertificateValidator.Validate(
            server,
            chain: null,
            SslPolicyErrors.None,
            ca));
        Assert.IsFalse(EndpointCertificateValidator.Validate(
            server,
            chain: null,
            SslPolicyErrors.RemoteCertificateNameMismatch,
            ca));
    }

    [TestMethod]
    public void WebSocketPathMustBeRelative()
    {
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://controller.example.test"));
        using EndpointTransport transport = EndpointTransportFactory.Create(endpoint);

        Assert.ThrowsExactly<ArgumentException>(
            () => transport.BuildWebSocketUri("https://other.example.test/logs"));
    }

    [TestMethod]
    public async Task OptionsResolverLoadsSecretAndCustomCaWithoutConnecting()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointTransportOptionsResolver resolver = new(secretStore, certificateStore);
        using X509Certificate2 ca = CreateCaCertificate("ClashTray Resolver CA");
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("private"),
                "Private",
                new Uri("https://controller.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };

        try
        {
            await secretStore.SetAsync("private-secret", "controller-secret");
            await certificateStore.SetAsync(
                "private-ca",
                ca.Export(X509ContentType.Cert));
            EndpointRecord record = new(
                descriptor,
                SecretReference: "private-secret",
                CertificateReference: "private-ca");

            using EndpointTransportOptionsLease lease = await resolver.ResolveAsync(record);

            Assert.AreEqual("controller-secret", lease.Options.Secret);
            Assert.IsNotNull(lease.Options.CustomCaCertificate);
            Assert.AreEqual(ca.Thumbprint, lease.Options.CustomCaCertificate!.Thumbprint);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task OptionsResolverUsesSystemTrustWithoutLoadingACustomCa()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointTransportOptionsResolver resolver = new(secretStore, certificateStore);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("public"),
            "Public",
            new Uri("https://controller.example.test"));

        try
        {
            await secretStore.SetAsync("public-secret", "controller-secret");
            EndpointTransportOptionsLease lease = await resolver.ResolveAsync(new EndpointRecord(
                descriptor,
                SecretReference: "public-secret"));
            using (lease)
            {
                Assert.AreEqual("controller-secret", lease.Options.Secret);
                Assert.IsNull(lease.Options.CustomCaCertificate);
            }
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task OptionsResolverRejectsUnacknowledgedExplicitHttp()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointTransportOptionsResolver resolver = new(
            new EndpointSecretStore(paths),
            new EndpointCertificateStore(paths));
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("lab"),
            "Lab",
            new Uri("http://controller.example.test"),
            allowExplicitHttp: true);

        try
        {
            EndpointSessionConnectException exception = await Assert.ThrowsExactlyAsync<EndpointSessionConnectException>(
                () => resolver.ResolveAsync(new EndpointRecord(descriptor)));

            Assert.AreEqual(EndpointSessionState.Failed, exception.FailureState);
            StringAssert.Contains(exception.Message, "明文", StringComparison.Ordinal);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(61)]
    public void TestLeafCanBeIssuedThroughoutAnyPositiveIssuerWindow(int seconds)
    {
        DateTimeOffset start = new(2049, 12, 31, 23, 59, 59, TimeSpan.Zero);
        using X509Certificate2 ca = CreateCertificateAuthority("Validity test", X509KeyUsageFlags.KeyCertSign,
            start, start.AddSeconds(seconds));
        using X509Certificate2 leaf = CreateServerCertificate(ca, "localhost");
        Assert.IsTrue(ca.NotBefore <= leaf.NotBefore && leaf.NotBefore < leaf.NotAfter && leaf.NotAfter <= ca.NotAfter);
    }

    private static string CreateRoot() => Path.Combine(
        Path.GetTempPath(),
        "ClashTrayTests",
        Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static X509Certificate2 CreateCaCertificate(string commonName)
        => CreateCertificateAuthority(
            commonName,
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign);

    private static X509Certificate2 CreateCertificateAuthority(
        string commonName,
        X509KeyUsageFlags keyUsage, DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        TestCertificateAuthority.Create($"CN={commonName}", keyUsage, start, end);

    private static X509Certificate2 CreateServerCertificate(
        X509Certificate2 ca,
        string dnsName)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new(
            $"CN={dnsName}",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        SubjectAlternativeNameBuilder subjectAlternativeName = new();
        subjectAlternativeName.AddDnsName(dnsName);
        request.CertificateExtensions.Add(subjectAlternativeName.Build());
        return TestCertificateAuthority.Issue(request, ca, [1, 2, 3, 4]);
    }
}
