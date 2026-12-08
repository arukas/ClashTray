using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Testing;
using System.Diagnostics.CodeAnalysis;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class OfficialMihomoInteropTests
{
    [TestMethod]
    public async Task TemporaryDirectoryCleanupRetriesTransientFileLock()
    {
        string root = TestFixtureDirectory.Create();
        Directory.CreateDirectory(root);
        string lockedFilePath = Path.Combine(root, "cache.db");
        FileStream lockedFile = new(
            lockedFilePath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            Task cleanup = DeleteTemporaryDirectoryWithRetryAsync(root);
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            await lockedFile.DisposeAsync();
            await cleanup;

            Assert.IsFalse(Directory.Exists(root));
        }, async () =>
        {
            await lockedFile.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task OfficialMihomoValidatesConfigAfterManagedMultilineYamlReplacement()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive(
                "Official Mihomo payload not found. Set CLASHTRAY_MIHOMO_PATH or build the packaging payload to run this test.");
            return;
        }

        ManagedCoreVerifier.ValidateWindowsAmd64Executable(executablePath);
        string root = TestFixtureDirectory.Create();
        Directory.CreateDirectory(root);
        string sourcePath = Path.Combine(root, "source.yaml");
        string outputPath = Path.Combine(root, "managed.yaml");
        string source = "secret: >-" + Environment.NewLine
            + "  stale secret" + Environment.NewLine
            + "  continuation" + Environment.NewLine
            + "external-controller: |" + Environment.NewLine
            + "  0.0.0.0:1" + Environment.NewLine
            + "  stale controller" + Environment.NewLine
            + "allow-lan: 'true" + Environment.NewLine
            + "  stale setting'" + Environment.NewLine
            + "mode: rule" + Environment.NewLine
            + "proxies: []" + Environment.NewLine
            + "proxy-groups: []" + Environment.NewLine
            + "rules: []" + Environment.NewLine
            + "tun:" + Environment.NewLine
            + "  enable: false" + Environment.NewLine;
        await File.WriteAllTextAsync(sourcePath, source);
        int[] selectedPorts = LoopbackPortReservations.Allocate(4);
        AppSettings settings = new(
            ControllerPort: selectedPorts[0],
            HttpPort: selectedPorts[1],
            MixedPort: selectedPorts[2],
            SocksPort: selectedPorts[3]);
        MihomoProcessManager manager = new();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string builtPath = await RuntimeConfigBuilder.BuildForCoreStartAsync(
                sourcePath,
                outputPath,
                settings,
                externalUiPath: null);
            string built = await File.ReadAllTextAsync(builtPath);
            Assert.IsFalse(built.Contains("stale secret", StringComparison.Ordinal));
            Assert.IsFalse(built.Contains("stale controller", StringComparison.Ordinal));
            Assert.IsFalse(built.Contains("stale setting", StringComparison.Ordinal));
            Assert.IsTrue(built.Contains($"external-controller: 127.0.0.1:{settings.ControllerPort}", StringComparison.Ordinal));
            Assert.IsTrue(built.Contains("secret: ''", StringComparison.Ordinal));

            bool valid = await manager.ValidateAsync(new(executablePath, builtPath, root, Path.Combine(root, "ui")));
            Assert.IsTrue(valid, "Official Mihomo rejected the configuration produced by RuntimeConfigBuilder.");
            Assert.AreEqual(source, await File.ReadAllTextAsync(sourcePath), "The source YAML must remain unchanged.");
        }, async () =>
        {
            await manager.DisposeAsync();
            await DeleteTemporaryDirectoryWithRetryAsync(root);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "TestFixtureDirectory.RunAsync always invokes the explicit cleanup delegate that disposes this process manager, preserving body and cleanup failures.")]
    public async Task OfficialMihomoUsesManagedValuesBeforeExplicitDocumentEnd()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive(
                "Official Mihomo payload not found. Set CLASHTRAY_MIHOMO_PATH or build the packaging payload to run this test.");
            return;
        }

        ManagedCoreVerifier.ValidateWindowsAmd64Executable(executablePath);
        string root = TestFixtureDirectory.Create();
        Directory.CreateDirectory(root);
        string sourcePath = Path.Combine(root, "explicit-end.yaml");
        string outputPath = Path.Combine(root, "managed.yaml");
        string source = "---" + Environment.NewLine
            + "mode: direct" + Environment.NewLine
            + "allow-lan: true" + Environment.NewLine
            + "tun:" + Environment.NewLine
            + "  enable: false" + Environment.NewLine
            + "  stack: |-" + Environment.NewLine
            + "    gvisor" + Environment.NewLine
            + "proxies: []" + Environment.NewLine
            + "proxy-groups: []" + Environment.NewLine
            + "rules: []" + Environment.NewLine
            + "..." + Environment.NewLine;
        await File.WriteAllTextAsync(sourcePath, source);

        int[] selectedPorts = LoopbackPortReservations.Allocate(4);
        AppSettings settings = new(
            ControllerPort: selectedPorts[0],
            HttpPort: selectedPorts[1],
            MixedPort: selectedPorts[2],
            SocksPort: selectedPorts[3],
            AllowLan: false,
            TunEnabled: true,
            TunStack: "system");
        MihomoProcessManager manager = new();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await RuntimeConfigBuilder.BuildForCoreStartAsync(
                sourcePath,
                outputPath,
                settings,
                externalUiPath: null);
            MihomoProcessOptions options = new(executablePath, outputPath, root, Path.Combine(root, "ui"));
            bool valid = await manager.ValidateAsync(options);
            Assert.IsTrue(valid, "Official Mihomo rejected the managed configuration.");

            await manager.StartAsync(options);
            using HttpClient httpClient = new();
            MihomoApiClient api = new(
                httpClient,
                new Uri($"http://127.0.0.1:{settings.ControllerPort}/"),
                string.Empty);
            using JsonDocument version = await api.GetVersionAsync();
            Assert.AreEqual(BundledMihomo.Version, MihomoDataParser.ParseVersion(version));

            using JsonDocument configuration = await api.GetConfigurationAsync(force: false);
            JsonElement effective = configuration.RootElement;
            Assert.AreEqual(settings.MixedPort, effective.GetProperty("mixed-port").GetInt32());
            Assert.AreEqual(settings.AllowLan, effective.GetProperty("allow-lan").GetBoolean());
            JsonElement tun = effective.GetProperty("tun");
            Assert.IsFalse(tun.GetProperty("enable").GetBoolean());
            Assert.IsTrue(string.Equals("system", tun.GetProperty("stack").GetString(), StringComparison.OrdinalIgnoreCase));
            Assert.AreEqual(source, await File.ReadAllTextAsync(sourcePath));
        }, async () =>
        {
            await manager.DisposeAsync();
            await DeleteTemporaryDirectoryWithRetryAsync(root);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task PinnedMihomoStartsWithTunDisabledAndServesLoopbackController()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive(
                "Official Mihomo payload not found. Set CLASHTRAY_MIHOMO_PATH or build the packaging payload to run this test.");
            return;
        }

        ManagedCoreVerifier.ValidateWindowsAmd64Executable(executablePath);
        string root = TestFixtureDirectory.Create();
        Directory.CreateDirectory(root);
        string configurationPath = Path.Combine(root, "controller-only.yaml");
        int[] ports = LoopbackPortReservations.Allocate(2);
        int controllerPort = ports[0];
        int mixedPort = ports[1];
        await File.WriteAllTextAsync(
            configurationPath,
            $"mixed-port: {mixedPort}{Environment.NewLine}"
            + $"external-controller: 127.0.0.1:{controllerPort}{Environment.NewLine}"
            + $"secret: \"\"{Environment.NewLine}"
            + $"allow-lan: false{Environment.NewLine}"
            + $"ipv6: false{Environment.NewLine}"
            + $"mode: rule{Environment.NewLine}"
            + $"log-level: info{Environment.NewLine}"
            + $"proxies: []{Environment.NewLine}"
            + $"proxy-groups: []{Environment.NewLine}"
            + $"rules: []{Environment.NewLine}"
            + $"tun:{Environment.NewLine}"
            + $"  enable: false{Environment.NewLine}");

        MihomoProcessManager manager = new MihomoProcessManager();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            MihomoProcessOptions options = new(executablePath, configurationPath, root, Path.Combine(root, "ui"));
            bool valid = await manager.ValidateAsync(options);
            Assert.IsTrue(valid, "The pinned Mihomo executable rejected the controller-only configuration.");

            await manager.StartAsync(options);
            long generation = manager.Generation;
            Assert.AreEqual(CoreState.Starting, manager.State);

            using HttpClient httpClient = new HttpClient();
            MihomoApiClient api = new(
                httpClient,
                new Uri($"http://127.0.0.1:{controllerPort}/"),
                string.Empty);
            string version = await WaitForVersionAsync(api);
            Assert.AreEqual(BundledMihomo.Version, version);

            LocalCoreProcessIdentity processIdentity = manager.CaptureRunningProcessIdentity()
                ?? throw new AssertFailedException("The managed Mihomo process identity was not available.");
            using (JsonDocument readinessConfiguration = await api.GetConfigurationAsync(force: false))
            {
                MihomoListenerPorts readinessPorts = MihomoDataParser.ParseListenerPorts(readinessConfiguration);
                Assert.AreEqual(mixedPort, readinessPorts.Mixed);
            }

            Assert.IsTrue(
                WindowsListenerOwnerTable.IsOwnedBy(
                    IPAddress.Loopback,
                    controllerPort,
                    PortTransport.Tcp,
                    processIdentity),
                "The controller listener must belong to the just-started managed process.");
            Assert.IsTrue(
                WindowsListenerOwnerTable.IsPortOwnedBy(mixedPort, PortTransport.Tcp, processIdentity),
                "The configured Mixed listener must belong to the just-started managed process.");
            Assert.IsTrue(manager.TryMarkReady(generation), "Only the current generation may be marked ready.");
            Guid liveInstance = manager.InstanceId;
            string invalidPath = Path.Combine(root, "invalid-candidate.yaml");
            await File.WriteAllTextAsync(invalidPath, "mixed-port: [invalid\n");
            MihomoProcessOptions invalid = new(executablePath, invalidPath, root, Path.Combine(root, "ui"));
            (MihomoProcessOptions Candidate, bool Accepted)[] attempts = [(invalid, false), (options, true), (invalid, false)];
            foreach ((MihomoProcessOptions candidate, bool accepted) in attempts)
            {
                Assert.AreEqual(accepted, await manager.ValidateAsync(candidate));
                Assert.AreEqual(CoreState.Running, manager.State);
                Assert.AreEqual(generation, manager.Generation);
                Assert.AreEqual(liveInstance, manager.InstanceId);
                Assert.AreEqual(processIdentity, manager.CaptureRunningProcessIdentity());
                using JsonDocument unchanged = await api.GetVersionAsync();
                Assert.AreEqual(BundledMihomo.Version, MihomoDataParser.ParseVersion(unchanged));
            }
            using JsonDocument configuration = await api.GetConfigurationAsync(force: false);
            bool? tunEnabled = MihomoDataParser.ParseTunEnabled(configuration);
            Assert.IsNotNull(tunEnabled);
            Assert.IsFalse(tunEnabled.Value, "The real-core smoke configuration must keep TUN disabled.");

            using CancellationTokenSource webSocketTimeout = new(TimeSpan.FromSeconds(10));
            using ClientWebSocket logsSocket = await api.ConnectWebSocketAsync(
                "/logs?level=info&format=structured",
                webSocketTimeout.Token);
            Assert.AreEqual(WebSocketState.Open, logsSocket.State);

            AppPaths paths = new(Path.Combine(root, "desktop"), Path.Combine(root, "service"));
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths,
                remoteRefreshDelayAsync: static (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
            EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new("interop"), "Interop",
                new Uri($"http://127.0.0.1:{controllerPort}/"), allowExplicitHttp: true);
            await runtime.ProvisionRemoteEndpointAsync(endpoint, null, null, DateTimeOffset.UtcNow);
            using CancellationTokenSource selectTimeout = new(TimeSpan.FromSeconds(15));
            await runtime.SelectEndpointAsync(endpoint.Id, selectTimeout.Token);
            ControllerSessionSnapshot selected = runtime.AppSnapshot.ActiveController;
            Assert.AreEqual(EndpointSessionState.Connected, selected.State, selected.ErrorMessage);
            Assert.AreEqual(ProxyMode.Rule, selected.Status?.Mode);
            Assert.IsNotNull(selected.LastConfirmedAt);
            await VerifyRemoteLogDeliveryAsync(runtime, mixedPort);
        }, async () =>
        {
            await manager.DisposeAsync();
            await DeleteTemporaryDirectoryWithRetryAsync(root);
        });
    }

    private static async Task VerifyRemoteLogDeliveryAsync(ClashTrayRuntime runtime, int mixedPort)
    {
        using TcpListener destination = new(IPAddress.Loopback, 0);
        destination.Start();
        string address = destination.LocalEndpoint.ToString()!;
        byte[] request = System.Text.Encoding.ASCII.GetBytes($"CONNECT {address} HTTP/1.1\r\nHost: {address}\r\n\r\nx");
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(8));
        while (!runtime.AppSnapshot.ActiveController.Logs.Any(log => log.Source == "mihomo/Interop"
            && log.Message.Contains(address, StringComparison.Ordinal)))
        {
            using TcpClient client = new();
            await client.ConnectAsync(IPAddress.Loopback, mixedPort, timeout.Token);
            await client.GetStream().WriteAsync(request, timeout.Token);
            using TcpClient forwarded = await destination.AcceptTcpClientAsync(timeout.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
        runtime.ClearLogs();
        Assert.IsFalse(runtime.AppSnapshot.ActiveController.Logs.Any(log => log.Message.Contains(address, StringComparison.Ordinal)));
    }

    private static Task DeleteTemporaryDirectoryWithRetryAsync(string directoryPath) => TestFixtureDirectory.DeleteAsync(directoryPath);

    private static async Task<string> WaitForVersionAsync(MihomoApiClient api)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        Exception? lastException = null;
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                using JsonDocument version = await api.GetVersionAsync(timeout.Token);
                string? value = MihomoDataParser.ParseVersion(version);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }

                lastException = new InvalidDataException("Mihomo returned an empty version.");
            }
            catch (HttpRequestException exception)
            {
                lastException = exception;
            }
            catch (SocketException exception)
            {
                lastException = exception;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await Task.Delay(100, timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                break;
            }
        }

        throw new TimeoutException("Mihomo loopback controller did not become ready within 10 seconds.", lastException);
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task SwitchingBetweenTwoPinnedControllersKeepsTheirModesAndRulesIndependent()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Two instances of the pinned core are required."); return; }
        await using TestFixtureDirectory fixture = new();
        await using MihomoProcessManager first = new();
        await using MihomoProcessManager second = new();
        using HttpClientHandler handler = new() { UseProxy = false, CheckCertificateRevocationList = true };
        using HttpClient direct = new(handler, disposeHandler: false);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        int[] ports = LoopbackPortReservations.Allocate(2);
        AppPaths paths = new(Path.Combine(fixture.Root, "desktop"), Path.Combine(fixture.Root, "service"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths,
            remoteRefreshDelayAsync: (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        string[] ids = ["first", "second"];
        MihomoApiClient[] controllers = new MihomoApiClient[2];
        ProxyMode[] expectedModes = [ProxyMode.Rule, ProxyMode.Direct];
        for (int i = 0; i < ids.Length; i++)
        {
            string directory = Directory.CreateDirectory(Path.Combine(fixture.Root, ids[i])).FullName;
            string path = Path.Combine(directory, "core.yaml");
            string initialMode = i == 0 ? "rule" : "direct";
            await File.WriteAllTextAsync(path, $"external-controller: 127.0.0.1:{ports[i]}\nsecret: ''\nallow-lan: false\n"
                + $"mode: {initialMode}\ntun: {{enable: false}}\n"
                + $"rules:\n  - DOMAIN,{ids[i]}.example.test,DIRECT\n  - MATCH,DIRECT\n", deadline.Token);
            MihomoProcessManager core = i == 0 ? first : second;
            await core.StartAsync(new(executable, path, directory, Path.Combine(directory, "ui")), deadline.Token);
            Uri address = new($"http://127.0.0.1:{ports[i]}/");
            controllers[i] = new MihomoApiClient(direct, address, string.Empty);
            Assert.AreEqual(BundledMihomo.Version, await WaitForVersionAsync(controllers[i]));
            LocalCoreProcessIdentity? identity = core.CaptureRunningProcessIdentity();
            Assert.IsNotNull(identity);
            Assert.IsTrue(WindowsListenerOwnerTable.IsOwnedBy(IPAddress.Loopback, ports[i], PortTransport.Tcp, identity));
            EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new(ids[i]), ids[i], address, allowExplicitHttp: true);
            await runtime.ProvisionRemoteEndpointAsync(endpoint, null, null, DateTimeOffset.UtcNow, deadline.Token);
        }

        List<EndpointCommandTarget> previousTargets = [];
        (int Index, ProxyMode Mode)[] actions = [(0, ProxyMode.Global), (1, ProxyMode.Rule), (0, ProxyMode.Direct)];
        foreach ((int index, ProxyMode mode) in actions)
        {
            EndpointSession? session = await runtime.SelectEndpointAsync(new(ids[index]), deadline.Token);
            Assert.IsNotNull(session);
            Assert.AreEqual(expectedModes[index], runtime.AppSnapshot.ActiveController.Status?.Mode);
            await runtime.RefreshDataAsync(deadline.Token);
            string[] domains = runtime.AppSnapshot.ActiveController.Rules.Where(rule => rule.Payload.EndsWith(".example.test", StringComparison.Ordinal))
                .Select(rule => rule.Payload).ToArray();
            CollectionAssert.AreEqual(new[] { ids[index] + ".example.test" }, domains);
            foreach (EndpointCommandTarget stale in previousTargets)
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SetModeAsync(mode, stale, deadline.Token));
                await AssertControllerModesAsync();
            }
            await runtime.SetModeAsync(mode, deadline.Token);
            expectedModes[index] = mode;
            await AssertControllerModesAsync();
            previousTargets.Add(new EndpointCommandTarget(session.Endpoint.Id, session.Generation));
        }

        async Task AssertControllerModesAsync()
        {
            for (int i = 0; i < controllers.Length; i++)
            {
                using JsonDocument config = await controllers[i].GetConfigurationAsync(force: false, deadline.Token);
                Assert.AreEqual(expectedModes[i], MihomoDataParser.ParseMode(config), ids[i]);
            }
        }
    }

    private static string? FindMihomoExecutable() => OfficialMihomoTestSupport.FindMihomoExecutable();


}
