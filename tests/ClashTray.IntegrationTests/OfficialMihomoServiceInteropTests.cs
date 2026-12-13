using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Service;
using ClashTray.Testing;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed partial class OfficialMihomoServiceInteropTests
{
    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceStartAndRestartGrantBoundDesktopIdentityQueriesBeforePublishingReady()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official pinned Mihomo is required for service process permissions."); return; }
        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executable);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            (_, ServiceCorePayload payload) = await WriteCleanupConfigurationAsync(runtimeDirectory);
            using WindowsIdentity caller = WindowsIdentity.GetCurrent(TokenAccessLevels.Duplicate | TokenAccessLevels.Query);
            using Microsoft.Win32.SafeHandles.SafeAccessTokenHandle desktop =
                QueryLimitedProcessIdentityTests.CreateCallerWithoutPrivileges(caller.AccessToken);
            int restrictedProcesses = 0;
            await using ServiceRuntimeController controller = new(paths, caller.User!.Value,
                new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: (_, _) =>
                {
                    RestrictFixtureCoreProcess(paths.ManagedCoreExecutable, caller.User);
                    restrictedProcesses++;
                    return Task.CompletedTask;
                });
            using HttpClient http = new();
            CoreRuntimeBinding? previous = null;
            foreach (ServiceCommand command in new[] { ServiceCommand.StartCore, ServiceCommand.RestartCore })
            {
                ServiceResponse response = await controller.HandleAsync(new(Guid.NewGuid(), command,
                    JsonSerializer.Serialize(payload), ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
                Assert.IsTrue(response.Succeeded, $"{command}: {response.Error}; controller={payload.ControllerPort}, mixed={payload.MixedPort}");
                CoreRuntimeBinding binding = response.RuntimeBinding!;
                Assert.IsNotNull(binding);
                LocalCoreProcessIdentity identity = new(binding.ProcessId, binding.ProcessStartedUtcTicks, binding.ExecutablePath);
                MihomoApiClient api = new(http, new Uri($"http://127.0.0.1:{binding.ControllerPort}/"), string.Empty,
                    controllerOwnershipValidator: () => WindowsListenerOwnerTable.IsOwnedBy(
                        IPAddress.Loopback, binding.ControllerPort, PortTransport.Tcp, identity));
                WindowsIdentity.RunImpersonated(desktop, () =>
                {
                    using JsonDocument version = api.GetVersionAsync().GetAwaiter().GetResult();
                    Assert.AreEqual(BundledMihomo.Version, MihomoDataParser.ParseVersion(version));
                    foreach (ProxyMode mode in Enum.GetValues<ProxyMode>())
                    {
                        api.SetModeAsync(mode).GetAwaiter().GetResult();
                        using JsonDocument configuration = api.GetConfigurationAsync(false).GetAwaiter().GetResult();
                        Assert.AreEqual(mode, MihomoDataParser.ParseMode(configuration));
                    }
                    if (previous is not null)
                    {
                        Assert.AreNotEqual(previous.InstanceId, binding.InstanceId);
                        Assert.IsFalse(WindowsListenerOwnerTable.IsCurrentProcessIdentity(new(
                            previous.ProcessId, previous.ProcessStartedUtcTicks, previous.ExecutablePath)));
                    }
                });
                previous = binding;
            }
            Assert.AreEqual(2, restrictedProcesses, "Every new service-owned process must receive its own query grant.");
            Assert.IsTrue((await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StopCore,
                ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None)).Succeeded);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task FailedDesktopQueryGrantStopsTheUnpublishedCore()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official pinned Mihomo is required for query-grant rollback."); return; }
        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executable);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            (_, ServiceCorePayload payload) = await WriteCleanupConfigurationAsync(runtimeDirectory);
            using WindowsIdentity caller = WindowsIdentity.GetCurrent();
            LocalCoreProcessIdentity? launched = null;
            await using ServiceRuntimeController controller = new(paths, "invalid-bound-user-sid",
                new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: (_, _) =>
                {
                    launched = RestrictFixtureCoreProcess(paths.ManagedCoreExecutable, caller.User!);
                    return Task.CompletedTask;
                });
            ServiceResponse response = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StartCore,
                JsonSerializer.Serialize(payload), ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            Assert.IsNotNull(launched, "The failure must occur after a real core was launched.");
            Assert.IsFalse(response.Succeeded);
            Assert.IsNull(response.RuntimeBinding);
            ServiceResponse status = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.GetStatus,
                ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            Assert.AreEqual(CoreState.Stopped, status.Core);
            Assert.IsNull(status.RuntimeBinding);
            Process[] remaining = Process.GetProcessesByName("mihomo");
            try { Assert.IsFalse(remaining.Any(process => process.Id == launched.ProcessId), "Rollback must actually exit the child, not merely make its identity unqueryable."); }
            finally { foreach (Process process in remaining) { process.Dispose(); } }
        });
    }

    private static LocalCoreProcessIdentity RestrictFixtureCoreProcess(string executablePath, SecurityIdentifier owner)
    {
        Process[] candidates = Process.GetProcessesByName("mihomo");
        try
        {
            foreach (Process process in candidates)
            {
                LocalCoreProcessIdentity identity;
                try { identity = WindowsListenerOwnerTable.CaptureProcessIdentity(process.Id); }
                catch (Win32Exception) { continue; }
                if (!string.Equals(identity.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase)) { continue; }
                QueryLimitedProcessIdentityTests.SetServiceOnlyDacl(process.SafeHandle, owner);
                return identity;
            }
            throw new InvalidOperationException("The isolated fixture core process was not found.");
        }
        finally { foreach (Process process in candidates) { process.Dispose(); } }
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceReclaimsOwnedCoreWhenStartupIsCanceledBeforeReadyCommit()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for startup cancellation cleanup coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        TaskCompletionSource<int> coreStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ServiceRuntimeController? controller = null;
        bool disposed = false;
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(2);
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            string configurationPath = Path.Combine(runtimeDirectory, "startup-cancel.yaml");
            await File.WriteAllTextAsync(configurationPath, BuildConflictConfiguration(controllerPort, mixedPort));
            ServiceCorePayload payload = new(
                configurationPath,
                runtimeDirectory,
                controllerPort,
                string.Empty,
                MixedPort: mixedPort);
            controller = new ServiceRuntimeController(
                paths,
                managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(),
                restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: async (port, cancellationToken) =>
                {
                    coreStarted.TrySetResult(port);
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                });

            Task<ServiceResponse> start = StartServiceCoreAsync(controller, payload);
            Task first = await Task.WhenAny(coreStarted.Task, start, Task.Delay(TimeSpan.FromSeconds(10)));
            if (ReferenceEquals(first, start))
            {
                ServiceResponse earlyResponse = await start;
                Assert.Fail($"Core start completed before the cancellation checkpoint: {earlyResponse.Error}");
            }

            Assert.IsTrue(ReferenceEquals(first, coreStarted.Task), "Core start did not reach the cancellation checkpoint within 10 seconds.");
            Assert.AreEqual(controllerPort, await coreStarted.Task);

            await controller.DisposeAsync();
            disposed = true;
            ServiceResponse canceledStart = await start;
            Assert.IsFalse(canceledStart.Succeeded, canceledStart.Error);
            Assert.AreEqual(CoreState.Stopped, controller.CoreState);
            Assert.IsFalse(WindowsListenerOwnerTable.HasListener(controllerPort, PortTransport.Tcp));
            Assert.IsFalse(WindowsListenerOwnerTable.HasListener(mixedPort, PortTransport.Tcp));
        }, async () =>
        {
            if (controller is not null && !disposed)
            {
                await controller.DisposeAsync();
            }

            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServiceStartsRestartsAndStopsPinnedMihomoWithTunPermanentlyDisabled()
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
        AppPaths paths = new(
            Path.Combine(root, "local"),
            Path.Combine(root, "program"));
        paths.EnsureProgramDataDirectories();
        string runtimeDirectory = Path.Combine(paths.RuntimeRoot, "mihomo");
        Directory.CreateDirectory(runtimeDirectory);
        File.Copy(executablePath, paths.ManagedCoreExecutable);
        string executableSha256 = await ComputeSha256Async(paths.ManagedCoreExecutable);
        await File.WriteAllTextAsync(
            paths.ManagedCoreMetadata,
            JsonSerializer.Serialize(new ManagedCoreMetadata(
                BundledMihomo.Version,
                new Uri(
                    $"https://github.com/MetaCubeX/mihomo/releases/download/{BundledMihomo.Version}/mihomo-windows-amd64-{BundledMihomo.Version}.zip"),
                OfficialMihomoTestSupport.PinnedArchiveSha256,
                executableSha256)));

        int[] ports = LoopbackPortReservations.Allocate(2);
        int controllerPort = ports[0];
        int mixedPort = ports[1];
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
        ServiceRequest startRequest = new(
            Guid.NewGuid(),
            ServiceCommand.StartCore,
            JsonSerializer.Serialize(payload),
            ProtocolVersion: ServiceProtocol.CurrentVersion);
        DisabledTunNetworkHealthProbe healthProbe = new();

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ServiceRuntimeController controller = new(
                paths,
                managedUserSid: null,
                tunHealthProbe: healthProbe,
                restoreOwnedProxyStates: static () => { });

            ServiceResponse startResponse = await controller.HandleAsync(
                startRequest,
                CancellationToken.None);
            Assert.IsTrue(startResponse.Succeeded, startResponse.Error);
            Assert.AreEqual(CoreState.Running, startResponse.Core);
            Assert.IsNotNull(startResponse.RuntimeBinding);
            Assert.AreEqual(controllerPort, startResponse.RuntimeBinding.ControllerPort);
            Assert.AreEqual(mixedPort, startResponse.RuntimeBinding.MixedPort);
            Assert.IsTrue(startResponse.RuntimeBinding.ControllerReady);
            Assert.IsTrue(startResponse.RuntimeBinding.MixedReady);

            ServiceResponse statusResponse = await WaitForSafeStatusAsync(controller);
            Assert.IsTrue(statusResponse.Succeeded, statusResponse.Error);
            Assert.AreEqual(CoreState.Running, statusResponse.Core);
            Assert.AreEqual(TunState.Off, statusResponse.Tun);
            Assert.AreEqual(startResponse.RuntimeBinding, statusResponse.RuntimeBinding);

            using HttpClient httpClient = new();
            MihomoApiClient api = new(
                httpClient,
                new Uri($"http://127.0.0.1:{controllerPort}/"),
                string.Empty);
            string version = await WaitForVersionAsync(api);
            Assert.AreEqual(BundledMihomo.Version, version);

            ServiceResponse restartResponse = await controller.HandleAsync(
                new ServiceRequest(
                    Guid.NewGuid(),
                    ServiceCommand.RestartCore,
                    JsonSerializer.Serialize(payload),
                    ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(restartResponse.Succeeded, restartResponse.Error);
            Assert.AreEqual(CoreState.Running, restartResponse.Core);
            Assert.IsNotNull(restartResponse.RuntimeBinding);
            Assert.AreNotEqual(startResponse.RuntimeBinding.InstanceId, restartResponse.RuntimeBinding.InstanceId);

            ServiceResponse restartedStatus = await WaitForSafeStatusAsync(controller);
            Assert.IsTrue(restartedStatus.Succeeded, restartedStatus.Error);
            Assert.AreEqual(CoreState.Running, restartedStatus.Core);
            Assert.AreEqual(TunState.Off, restartedStatus.Tun);
            string restartedVersion = await WaitForVersionAsync(api);
            Assert.AreEqual(BundledMihomo.Version, restartedVersion);

            ServiceResponse stopResponse = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion),
                CancellationToken.None);
            Assert.IsTrue(stopResponse.Succeeded, stopResponse.Error);
            Assert.AreEqual(CoreState.Stopped, stopResponse.Core);
            Assert.AreEqual(TunState.Off, stopResponse.Tun);
            Assert.AreEqual(0, healthProbe.EnabledProbeCalls);
            Assert.IsGreaterThan(0, healthProbe.DisabledProbeCalls);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await DeleteTemporaryDirectoryAsync(root);
            }
        });
    }

    private static async Task<ServiceResponse> StartServiceCoreAsync(
        ServiceRuntimeController controller,
        ServiceCorePayload payload) => await controller.HandleAsync(
            new ServiceRequest(
                Guid.NewGuid(),
                ServiceCommand.StartCore,
                JsonSerializer.Serialize(payload),
                ProtocolVersion: ServiceProtocol.CurrentVersion),
            CancellationToken.None);

    private static string BuildConflictConfiguration(int controllerPort, int mixedPort) =>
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
        + $"  enable: false{Environment.NewLine}";

    private static async Task<(string Root, AppPaths Paths, string RuntimeDirectory)> CreateOfficialCoreFixtureAsync(
        string executablePath)
    {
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
        return (root, paths, runtimeDirectory);
    }

    private static Task DeleteTemporaryDirectoryAsync(string directoryPath) => TestFixtureDirectory.DeleteAsync(directoryPath);

    private static async Task<ServiceResponse> WaitForSafeStatusAsync(
        ServiceRuntimeController controller)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
        ServiceResponse? lastResponse = null;
        while (!timeout.IsCancellationRequested)
        {
            lastResponse = await controller.HandleAsync(
                new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion),
                timeout.Token);
            if (lastResponse.Succeeded
                && lastResponse.Core == CoreState.Running
                && lastResponse.Tun == TunState.Off)
            {
                return lastResponse;
            }

            await Task.Delay(100, timeout.Token);
        }

        throw new TimeoutException(
            $"Service did not confirm a running core with TUN off. Last response: {lastResponse?.Error ?? "none"}.");
    }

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

        throw new TimeoutException(
            "Mihomo loopback controller did not become ready within 10 seconds.",
            lastException);
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static string? FindMihomoExecutable() => OfficialMihomoTestSupport.FindMihomoExecutable();

    private sealed class DisabledTunNetworkHealthProbe : ITunNetworkHealthProbe
    {
        public int DisabledProbeCalls { get; private set; }

        public int EnabledProbeCalls { get; private set; }

        public Task<TunNetworkHealth> ProbeAsync(
            MihomoTunConfiguration configuration,
            TunNetworkExpectation expectation,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expectation == TunNetworkExpectation.Enabled)
            {
                EnabledProbeCalls++;
                throw new InvalidOperationException("This integration test must never probe an enabled TUN.");
            }

            DisabledProbeCalls++;
            return Task.FromResult(new TunNetworkHealth(
                InterfaceFound: false,
                HasValidAddress: false,
                HasRequiredRoute: false,
                HasRequiredDns: false,
                InterfaceName: null,
                Diagnostic: null,
                HasActiveRoute: false,
                HasActiveDns: false,
                ProbeSucceeded: true,
                RouteStateKnown: true));
        }
    }
}
