using System.Net;
using System.Net.Sockets;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Service;
using ClashTray.Testing;

namespace ClashTray.IntegrationTests;

public sealed partial class OfficialMihomoServiceInteropTests
{
    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceConfirmsProxyListenersOnTheConfiguredBindAddress()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for bind-address listener ownership coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(IPAddress.Loopback, IPAddress.Parse("127.0.0.2"));
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            string configurationPath = Path.Combine(runtimeDirectory, "specified-bind-address.yaml");
            await File.WriteAllTextAsync(
                configurationPath,
                $"mixed-port: {mixedPort}{Environment.NewLine}"
                + $"external-controller: 127.0.0.1:{controllerPort}{Environment.NewLine}"
                + $"secret: \"\"{Environment.NewLine}"
                + $"allow-lan: true{Environment.NewLine}"
                + $"bind-address: 127.0.0.2{Environment.NewLine}"
                + $"ipv6: false{Environment.NewLine}"
                + $"mode: rule{Environment.NewLine}"
                + $"log-level: info{Environment.NewLine}"
                + $"proxies: []{Environment.NewLine}"
                + $"proxy-groups: []{Environment.NewLine}"
                + $"rules: []{Environment.NewLine}"
                + $"tun:{Environment.NewLine}"
                + $"  enable: false{Environment.NewLine}");

            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { });

            ServiceResponse start = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    configurationPath,
                    runtimeDirectory,
                    controllerPort,
                    string.Empty,
                    MixedPort: mixedPort,
                    AllowLan: true));

            Assert.IsTrue(start.Succeeded, start.Error);
            Assert.IsNotNull(start.RuntimeBinding);
            Assert.AreEqual(mixedPort, start.RuntimeBinding.MixedPort);
            Assert.IsNotNull(start.RuntimeBinding.ListenerBindings);
            RuntimeListenerBinding[] mixedBindings = start.RuntimeBinding.ListenerBindings
                .Where(binding => binding.Name.StartsWith("mixed-", StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(2, mixedBindings.Length);
            Assert.IsTrue(mixedBindings.All(binding => binding.Address == "127.0.0.2"));
            Assert.IsTrue(mixedBindings.Any(binding => binding.Transport == RuntimeListenerTransport.Tcp));
            Assert.IsTrue(mixedBindings.Any(binding => binding.Transport == RuntimeListenerTransport.Udp));
            Assert.IsTrue(start.RuntimeBinding.ListenerBindings.Any(binding =>
                binding.Name == "controller"
                && binding.Address == "127.0.0.1"
                && binding.Port == start.RuntimeBinding.ControllerPort
                && binding.Transport == RuntimeListenerTransport.Tcp));

            ServiceResponse stop = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(stop.Succeeded, stop.Error);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceConfirmsWildcardProxyListenersWithoutChangingLoopbackController()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for wildcard listener ownership coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(IPAddress.Loopback, IPAddress.IPv6Any);
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            string configurationPath = Path.Combine(runtimeDirectory, "wildcard-bind-address.yaml");
            await File.WriteAllTextAsync(
                configurationPath,
                $"mixed-port: {mixedPort}{Environment.NewLine}"
                + $"external-controller: 127.0.0.1:{controllerPort}{Environment.NewLine}"
                + $"secret: \"\"{Environment.NewLine}"
                + $"allow-lan: true{Environment.NewLine}"
                + $"bind-address: \"*\"{Environment.NewLine}"
                + $"ipv6: false{Environment.NewLine}"
                + $"mode: rule{Environment.NewLine}"
                + $"log-level: info{Environment.NewLine}"
                + $"proxies: []{Environment.NewLine}"
                + $"proxy-groups: []{Environment.NewLine}"
                + $"rules: []{Environment.NewLine}"
                + $"tun:{Environment.NewLine}"
                + $"  enable: false{Environment.NewLine}");

            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { });

            ServiceResponse start = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    configurationPath,
                    runtimeDirectory,
                    controllerPort,
                    string.Empty,
                    MixedPort: mixedPort,
                    AllowLan: true));

            Assert.IsTrue(start.Succeeded, start.Error);
            Assert.IsNotNull(start.RuntimeBinding);
            Assert.IsNotNull(start.RuntimeBinding.ListenerBindings);
            RuntimeListenerBinding[] mixedBindings = start.RuntimeBinding.ListenerBindings
                .Where(binding => binding.Name.StartsWith("mixed-", StringComparison.Ordinal))
                .ToArray();
            Assert.AreEqual(2, mixedBindings.Length);
            Assert.IsTrue(mixedBindings.All(binding => binding.Address == IPAddress.IPv6Any.ToString()));
            Assert.IsTrue(mixedBindings.All(binding => binding.DualMode));
            Assert.IsTrue(mixedBindings.Any(binding => binding.Transport == RuntimeListenerTransport.Tcp));
            Assert.IsTrue(mixedBindings.Any(binding => binding.Transport == RuntimeListenerTransport.Udp));
            Assert.IsTrue(start.RuntimeBinding.ListenerBindings.Any(binding =>
                binding.Name == "controller"
                && binding.Address == IPAddress.Loopback.ToString()
                && binding.Port == start.RuntimeBinding.ControllerPort
                && binding.Transport == RuntimeListenerTransport.Tcp
                && !binding.DualMode));

            ServiceResponse stop = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(stop.Succeeded, stop.Error);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServicePreflightsFixedControllerMixedAndDnsConflictsWithoutLaunchingMihomo()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for listener conflict integration coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { });

            int[] httpPorts = LoopbackPortReservations.Allocate(3);
            int httpControllerPort = httpPorts[0];
            int httpMixedPort = httpPorts[1];
            int httpPort = httpPorts[2];
            using TcpListener httpConflict = new(IPAddress.Loopback, httpPort);
            httpConflict.Start();
            string httpConfiguration = Path.Combine(runtimeDirectory, "http-conflict.yaml");
            await File.WriteAllTextAsync(
                httpConfiguration,
                BuildConflictConfiguration(httpControllerPort, httpMixedPort)
                + $"port: {httpPort}{Environment.NewLine}");
            ServiceResponse httpResponse = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    httpConfiguration,
                    runtimeDirectory,
                    httpControllerPort,
                    string.Empty,
                    HttpPort: httpPort,
                    MixedPort: httpMixedPort));
            Assert.IsFalse(httpResponse.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ProxyPortConflict, httpResponse.ErrorCode);
            StringAssert.Contains(httpResponse.Error, "http", StringComparison.OrdinalIgnoreCase);

            int[] socksPorts = LoopbackPortReservations.Allocate(3);
            int socksControllerPort = socksPorts[0];
            int socksMixedPort = socksPorts[1];
            int socksPort = socksPorts[2];
            using TcpListener socksConflict = new(IPAddress.Loopback, socksPort);
            socksConflict.Start();
            string socksConfiguration = Path.Combine(runtimeDirectory, "socks-conflict.yaml");
            await File.WriteAllTextAsync(
                socksConfiguration,
                BuildConflictConfiguration(socksControllerPort, socksMixedPort)
                + $"socks-port: {socksPort}{Environment.NewLine}");
            ServiceResponse socksResponse = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    socksConfiguration,
                    runtimeDirectory,
                    socksControllerPort,
                    string.Empty,
                    SocksPort: socksPort,
                    MixedPort: socksMixedPort));
            Assert.IsFalse(socksResponse.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ProxyPortConflict, socksResponse.ErrorCode);
            StringAssert.Contains(socksResponse.Error, "socks", StringComparison.OrdinalIgnoreCase);

            int[] mixedPorts = LoopbackPortReservations.Allocate(2);
            int mixedPort = mixedPorts[0];
            int mixedControllerPort = mixedPorts[1];
            using TcpListener mixedConflict = new(IPAddress.Loopback, mixedPort);
            mixedConflict.Start();
            string mixedConfiguration = Path.Combine(runtimeDirectory, "mixed-conflict.yaml");
            await File.WriteAllTextAsync(mixedConfiguration, BuildConflictConfiguration(mixedControllerPort, mixedPort));
            ServiceResponse mixedResponse = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    mixedConfiguration,
                    runtimeDirectory,
                    mixedControllerPort,
                    string.Empty,
                    MixedPort: mixedPort));
            Assert.IsFalse(mixedResponse.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ProxyPortConflict, mixedResponse.ErrorCode);
            StringAssert.Contains(mixedResponse.Error, "mixed", StringComparison.OrdinalIgnoreCase);

            mixedConflict.Stop();
            int[] fixedPorts = LoopbackPortReservations.Allocate(2);
            int fixedControllerPort = fixedPorts[0];
            int fixedMixedPort = fixedPorts[1];
            using TcpListener controllerConflict = new(IPAddress.Loopback, fixedControllerPort);
            controllerConflict.Start();
            string fixedConfiguration = Path.Combine(runtimeDirectory, "fixed-controller-conflict.yaml");
            await File.WriteAllTextAsync(fixedConfiguration, BuildConflictConfiguration(fixedControllerPort, fixedMixedPort));
            ServiceResponse fixedResponse = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    fixedConfiguration,
                    runtimeDirectory,
                    fixedControllerPort,
                    string.Empty,
                    ControllerPortConflictPolicy.Fixed,
                    MixedPort: fixedMixedPort));
            Assert.IsFalse(fixedResponse.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ControllerPortConflict, fixedResponse.ErrorCode);

            controllerConflict.Stop();
            int[] dnsPorts = LoopbackPortReservations.Allocate(3);
            int dnsPort = dnsPorts[0];
            int dnsControllerPort = dnsPorts[1];
            int dnsMixedPort = dnsPorts[2];
            using TcpListener dnsConflict = new(IPAddress.Loopback, dnsPort);
            dnsConflict.Start();
            string dnsConfiguration = Path.Combine(runtimeDirectory, "dns-conflict.yaml");
            string dnsContent = BuildConflictConfiguration(dnsControllerPort, dnsMixedPort)
                + $"dns:{Environment.NewLine}"
                + $"    enable: true{Environment.NewLine}"
                + $"    listen: 127.0.0.1:{dnsPort}{Environment.NewLine}";
            await File.WriteAllTextAsync(dnsConfiguration, dnsContent);
            ServiceResponse dnsResponse = await StartServiceCoreAsync(
                controller,
                new ServiceCorePayload(
                    dnsConfiguration,
                    runtimeDirectory,
                    dnsControllerPort,
                    string.Empty,
                    MixedPort: dnsMixedPort));
            Assert.IsFalse(dnsResponse.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ProxyPortConflict, dnsResponse.ErrorCode);
            StringAssert.Contains(dnsResponse.Error, "dns", StringComparison.OrdinalIgnoreCase);
            Assert.AreEqual(dnsContent, await File.ReadAllTextAsync(dnsConfiguration));

            ServiceResponse status = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(status.Succeeded, status.Error);
            Assert.AreEqual(CoreState.Stopped, status.Core);
            Assert.IsNull(status.RuntimeBinding);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceRejectsEscapedDnsTcpConflictWithoutLaunchingMihomo()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for escaped DNS conflict coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(2);
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            using TcpListener conflict = new(IPAddress.Loopback, 0);
            conflict.Start();
            int dnsPort = ((IPEndPoint)conflict.LocalEndpoint).Port;
            string configurationPath = Path.Combine(runtimeDirectory, "escaped-dns.yaml");
            string yaml = BuildConflictConfiguration(controllerPort, mixedPort)
                + $"\"d\\u006es\":{Environment.NewLine}"
                + $"    enable: true{Environment.NewLine}"
                + $"    listen: 127.0.0.1:{dnsPort}{Environment.NewLine}";
            await File.WriteAllTextAsync(configurationPath, yaml);
            await using ServiceRuntimeController controller = new(paths, managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { });

            ServiceResponse response = await StartServiceCoreAsync(controller,
                new ServiceCorePayload(configurationPath, runtimeDirectory, controllerPort, string.Empty, MixedPort: mixedPort));

            Assert.IsFalse(response.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ProxyPortConflict, response.ErrorCode);
            StringAssert.Contains(response.Error, "dns", StringComparison.OrdinalIgnoreCase);
            Assert.AreEqual(yaml, await File.ReadAllTextAsync(configurationPath));
            ServiceResponse status = await controller.HandleAsync(new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus,
                ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            Assert.AreEqual(CoreState.Stopped, status.Core);
            Assert.IsNull(status.RuntimeBinding);
        }, async () =>
        {
            await DeleteTemporaryDirectoryAsync(root);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public Task ServiceReadinessTimeoutRetainsMissingUdpObservation() =>
        VerifyServiceReadinessTimeoutAsync(ListenerOwnerState.Missing);

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public Task ServiceReadinessTimeoutRetainsUnknownUdpObservation() =>
        VerifyServiceReadinessTimeoutAsync(ListenerOwnerState.Unknown);

    private static async Task VerifyServiceReadinessTimeoutAsync(ListenerOwnerState ownerState)
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for readiness timeout diagnostics.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string configurationPath = Path.Combine(runtimeDirectory, "readiness-timeout.yaml");
            int[] ports = LoopbackPortReservations.Allocate(2);
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            await File.WriteAllTextAsync(configurationPath, BuildConflictConfiguration(controllerPort, mixedPort));
            CancellationTokenSource? operationDeadline = null;
            bool observedUdp = false;
            await using ServiceRuntimeController controller = new(paths, managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                operationDeadlineForTest: lifetime => operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime),
                listenerInspectorForTest: (listener, identity) =>
                {
                    if (listener.Name != "mixed-udp")
                    {
                        return WindowsListenerOwnerTable.InspectListener(listener.Address, listener.Port,
                            listener.Transport, identity, listener.DualMode);
                    }

                    // Expire the command only after the relevant observation exists.
                    // Cold CI startup must not consume a short real-time fixture budget.
                    observedUdp = true;
                    operationDeadline!.Cancel();
                    return new ListenerOwnerObservation(ownerState, "deterministic UDP observation");
                });

            ServiceResponse response = await StartServiceCoreAsync(controller,
                new ServiceCorePayload(configurationPath, runtimeDirectory, controllerPort, string.Empty, MixedPort: mixedPort));

            string diagnostic = $"controllerPort={controllerPort}, mixedPort={mixedPort}, "
                + $"Succeeded={response.Succeeded}, Core={response.Core}, Tun={response.Tun}, "
                + $"ErrorCode={response.ErrorCode}, Error={response.Error}";
            Assert.IsFalse(response.Succeeded, diagnostic);
            Assert.IsTrue(observedUdp, "The diagnostic test must reach the injected UDP observation before expiry. " + diagnostic);
            Assert.AreEqual(ServiceErrorCode.OperationTimedOut, response.ErrorCode, diagnostic);
            StringAssert.Contains(response.Error, "mixed-udp", StringComparison.Ordinal);
            StringAssert.Contains(response.Error, $"127.0.0.1:{mixedPort}", StringComparison.Ordinal);
            StringAssert.Contains(response.Error, "Udp", StringComparison.Ordinal);
            StringAssert.Contains(response.Error, ownerState.ToString(), StringComparison.Ordinal);
            StringAssert.Contains(response.Error, "deterministic UDP observation", StringComparison.Ordinal);
            Assert.AreEqual(CoreState.Stopped, controller.CoreState);
        }, async () =>
        {
            await DeleteTemporaryDirectoryAsync(root);
        });
    }
}
