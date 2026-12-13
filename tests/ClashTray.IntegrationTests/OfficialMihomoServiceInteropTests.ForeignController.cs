using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Service;
using ClashTray.Testing;

namespace ClashTray.IntegrationTests;

public sealed partial class OfficialMihomoServiceInteropTests
{
    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceAvoidsForeignCompatibleControllerWithoutSendingAnyWriteRequest()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for the controller ownership regression.");
            return;
        }

        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureProgramDataDirectories();
        string runtimeDirectory = Path.Combine(paths.RuntimeRoot, "mihomo");
        Directory.CreateDirectory(runtimeDirectory);
        File.Copy(executablePath, paths.ManagedCoreExecutable);
        string executableSha256 = await ComputeSha256Async(paths.ManagedCoreExecutable);
        await File.WriteAllTextAsync(
            paths.ManagedCoreMetadata,
            JsonSerializer.Serialize(new ManagedCoreMetadata(
                BundledMihomo.Version,
                new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{BundledMihomo.Version}/mihomo-windows-amd64-{BundledMihomo.Version}.zip"),
                OfficialMihomoTestSupport.PinnedArchiveSha256,
                executableSha256)));

        int[] ports = LoopbackPortReservations.Allocate(2);
        int controllerPort = ports[0];
        int mixedPort = ports[1];
        await using ForeignCompatibleController foreignController = new(controllerPort);
        string configurationPath = Path.Combine(runtimeDirectory, "active.yaml");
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

        ServiceCorePayload payload = new(
            configurationPath,
            runtimeDirectory,
            controllerPort,
            string.Empty,
            MixedPort: mixedPort);
        ServiceRequest request = new(
            Guid.NewGuid(),
            ServiceCommand.StartCore,
            JsonSerializer.Serialize(payload),
            ProtocolVersion: ServiceProtocol.CurrentVersion);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { });

            ServiceResponse response = await controller.HandleAsync(request, CancellationToken.None);

            Assert.IsTrue(response.Succeeded, response.Error);
            Assert.IsFalse(
                foreignController.Requests.Any(IsControllerWriteMethod),
                "A listener owned by another process must receive zero controller writes.");
            Assert.IsNotNull(response.RuntimeBinding);
            Assert.AreEqual(controllerPort, response.RuntimeBinding.PreferredControllerPort);
            Assert.AreNotEqual(controllerPort, response.RuntimeBinding.ControllerPort);

            ServiceResponse stop = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(stop.Succeeded, stop.Error);
        }, async () =>
        {
            await DeleteTemporaryDirectoryAsync(root);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceRetriesWhenControllerPortIsTakenAfterPreflightWithoutControllingForeignMihomo()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for the controller preflight race regression.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        ForeignCompatibleController? competingController = null;
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(2);
            int preferredControllerPort = ports[0];
            int mixedPort = ports[1];
            string configurationPath = Path.Combine(runtimeDirectory, "controller-race.yaml");
            string configuration = BuildConflictConfiguration(preferredControllerPort, mixedPort);
            await File.WriteAllTextAsync(configurationPath, configuration);
            ServiceCorePayload payload = new(
                configurationPath,
                runtimeDirectory,
                preferredControllerPort,
                string.Empty,
                ControllerPortConflictPolicy.AutomaticFallback,
                MixedPort: mixedPort);

            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { },
                beforeCoreStartForTest: port => competingController ??= new ForeignCompatibleController(port));

            ServiceResponse start = await StartServiceCoreAsync(controller, payload);
            Assert.IsTrue(start.Succeeded, start.Error);
            Assert.IsNotNull(start.RuntimeBinding);
            Assert.AreEqual(preferredControllerPort, start.RuntimeBinding.PreferredControllerPort);
            Assert.AreNotEqual(preferredControllerPort, start.RuntimeBinding.ControllerPort);
            Assert.IsNotNull(competingController);

            ServiceResponse stop = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(stop.Succeeded, stop.Error);

            using HttpClient foreignClient = new();
            using HttpResponseMessage foreignResponse = await foreignClient.GetAsync(
                new Uri($"http://127.0.0.1:{competingController.Port}/version"));
            Assert.AreEqual(HttpStatusCode.OK, foreignResponse.StatusCode, "Stopping the managed core must leave the other controller alive.");
            Assert.IsFalse(competingController.Requests.Any(IsControllerWriteMethod));
        }, async () =>
        {
            if (competingController is not null)
            {
                await competingController.DisposeAsync();
            }

            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    private static bool IsControllerWriteMethod(string requestLine)
    {
        string method = requestLine.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return method is "POST" or "PUT" or "PATCH" or "DELETE";
    }

    private sealed class ForeignCompatibleController : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly Task _serverTask;
        private bool _tunEnabled = true;

        public ForeignCompatibleController(int port)
        {
            Port = port;
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _serverTask = ServeAsync(_lifetime.Token);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();
            _listener.Stop();
            _listener.Dispose();
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }

            _lifetime.Dispose();
        }

        private async Task ServeAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken);
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
                string requestLine = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
                Requests.Enqueue(requestLine);
                string[] parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken)))
                {
                }

                if (parts.Length < 2)
                {
                    continue;
                }

                if (parts[0] == "PATCH" && parts[1] == "/configs")
                {
                    _tunEnabled = false;
                }

                string body = parts[1] switch
                {
                    "/version" => "{\"version\":\"v1.19.31\"}",
                    "/configs" => $"{{\"tun\":{{\"enable\":{(_tunEnabled ? "true" : "false")} }},\"mixed-port\":0 }}",
                    _ => "{}"
                };
                byte[] responseBody = Encoding.UTF8.GetBytes(body);
                byte[] header = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, cancellationToken);
                await stream.WriteAsync(responseBody, cancellationToken);
            }
        }
    }
}
