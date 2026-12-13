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
    public async Task SaturatedObservationAndMutationQuotasStillConfirmTunOffAndStopTheOwnedOfficialProcess()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official pinned Mihomo is required for real cleanup admission."); return; }
        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executable);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            (string configuration, ServiceCorePayload payload) = await WriteCleanupConfigurationAsync(runtimeDirectory);
            DisabledTunNetworkHealthProbe probe = new();
            await using ServiceRuntimeController controller = new(paths, null, probe, restoreOwnedProxyStates: static () => { });
            ServiceRequest startRequest = new(Guid.NewGuid(), ServiceCommand.StartCore, JsonSerializer.Serialize(payload), ProtocolVersion: ServiceProtocol.CurrentVersion);
            ServiceResponse start = await controller.HandleAsync(startRequest, CancellationToken.None);
            Assert.IsTrue(start.Succeeded, start.Error);
            Assert.IsNotNull(start.RuntimeBinding);
            CoreRuntimeBinding binding = start.RuntimeBinding;
            using System.Diagnostics.Process ownedProcess = System.Diagnostics.Process.GetProcessById(binding.ProcessId);
            ServiceTunPayload tun = new(binding.ControllerPort, string.Empty, false, binding.InstanceId, binding.OwnerInstanceId);
            int probesBeforeStale = probe.DisabledProbeCalls;
            ServiceResponse stale = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.DisableTun,
                JsonSerializer.Serialize(tun with { InstanceId = Guid.NewGuid() }), ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            Assert.IsFalse(stale.Succeeded);
            Assert.AreEqual(ServiceErrorCode.ControllerOwnershipUnconfirmed, stale.ErrorCode);
            Assert.AreEqual(probesBeforeStale, probe.DisabledProbeCalls, "A stale binding never reaches the TUN transaction.");
            for (int index = 0; index < 128; index++)
            {
                Assert.IsTrue((await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None)).Succeeded);
            }
            // The start and stale request occupy two ordinary result slots.
            for (int index = 0; index < 126; index++)
            {
                ServiceResponse invalid = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StartCore, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
                Assert.IsFalse(invalid.Succeeded);
                Assert.AreNotEqual(ServiceErrorCode.OperationBusy, invalid.ErrorCode);
            }
            Assert.AreEqual(ServiceErrorCode.OperationBusy, (await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StartCore, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None)).ErrorCode);
            int probesBeforeDisable = probe.DisabledProbeCalls;
            ServiceRequest disableRequest = new(Guid.NewGuid(), ServiceCommand.DisableTun, JsonSerializer.Serialize(tun), ProtocolVersion: ServiceProtocol.CurrentVersion);
            ServiceResponse disabled = await controller.HandleAsync(disableRequest, CancellationToken.None);
            Assert.IsTrue(disabled.Succeeded, disabled.Error);
            Assert.AreEqual(TunState.Off, disabled.Tun);
            Assert.IsGreaterThan(probesBeforeDisable, probe.DisabledProbeCalls, "The service must execute the real controller/probe confirmation, not merely accept the request.");
            ServiceRequest stopRequest = new(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion);
            ServiceResponse stopped = await controller.HandleAsync(stopRequest, CancellationToken.None);
            Assert.IsTrue(stopped.Succeeded, stopped.Error);
            Assert.AreEqual(CoreState.Stopped, stopped.Core);
            using CancellationTokenSource exitDeadline = new(TimeSpan.FromSeconds(5));
            await ownedProcess.WaitForExitAsync(exitDeadline.Token);
            Assert.IsTrue(ownedProcess.HasExited);
            Assert.AreEqual(start, await controller.HandleAsync(startRequest with { RecoveryOnly = true }, CancellationToken.None));
            Assert.AreEqual(disabled, await controller.HandleAsync(disableRequest with { RecoveryOnly = true }, CancellationToken.None));
            Assert.AreEqual(stopped, await controller.HandleAsync(stopRequest with { RecoveryOnly = true }, CancellationToken.None));
            Console.WriteLine($"R2 actual official process: PID={binding.ProcessId}, HasExited={ownedProcess.HasExited}, disabledProbes={probe.DisabledProbeCalls}, preserved start/disable/stop results=True; config={Path.GetFileName(configuration)}");
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task WaitingCleanupGetsExecutionAfterHeldStartDespiteContinuedOrdinaryRequests()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official pinned Mihomo is required for cleanup scheduling."); return; }
        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executable);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            (_, ServiceCorePayload payload) = await WriteCleanupConfigurationAsync(runtimeDirectory);
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using ServiceRuntimeController controller = new(paths, null, new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: async (_, token) => { started.TrySetResult(); await release.Task.WaitAsync(token); });
            Task<ServiceResponse> start = StartServiceCoreAsync(controller, payload);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
            Task<ServiceResponse> cleanup = controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            try
            {
                Assert.IsFalse(cleanup.IsCompleted, "Accepted cleanup waits for the conflicting start rather than caching OperationBusy.");
                for (int index = 0; index < 256; index++)
                {
                    await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
                }
                for (int index = 0; index < 16; index++)
                {
                    ServiceResponse ordinary = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.RollbackCore, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
                    Assert.AreEqual(ServiceErrorCode.OperationBusy, ordinary.ErrorCode);
                }
                Assert.IsFalse(cleanup.IsCompleted);
            }
            finally { release.TrySetResult(); }
            Assert.IsTrue((await start).Succeeded);
            ServiceResponse stop = await cleanup.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.IsTrue(stop.Succeeded, stop.Error);
            Assert.AreEqual(CoreState.Stopped, controller.CoreState);
            Assert.IsLessThan(TimeSpan.FromSeconds(30), elapsed.Elapsed);
            Console.WriteLine($"R2 cleanup completed under continued pressure within original 30s deadline: {elapsed.Elapsed}; state={controller.CoreState}");
        });
    }

    private static async Task<(string Configuration, ServiceCorePayload Payload)> WriteCleanupConfigurationAsync(string runtimeDirectory)
    {
        int[] ports = LoopbackPortReservations.Allocate(2);
        int controllerPort = ports[0];
        int mixedPort = ports[1];
        string configuration = Path.Combine(runtimeDirectory, "cleanup-admission.yaml");
        await File.WriteAllTextAsync(configuration,
            $"mixed-port: {mixedPort}\nexternal-controller: 127.0.0.1:{controllerPort}\nsecret: \"\"\nallow-lan: false\nipv6: false\nmode: rule\nlog-level: info\nproxies: []\nproxy-groups: []\nrules: []\ntun:\n  enable: false\n");
        return (configuration, new(configuration, runtimeDirectory, controllerPort, string.Empty, MixedPort: mixedPort));
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task QueuedCleanupDeadlineReturnsRecoverableTimeoutWithoutClaimingProcessStopped()
    {
        string? executable = FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official pinned Mihomo is required for queued cleanup expiry."); return; }
        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executable);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            (_, ServiceCorePayload payload) = await WriteCleanupConfigurationAsync(runtimeDirectory);
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<CancellationTokenSource> cleanupDeadline = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int deadlines = 0;
            await using ServiceRuntimeController controller = new(paths, null, new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: async (_, token) => { entered.TrySetResult(); await release.Task.WaitAsync(token); },
                operationDeadlineForTest: lifetime =>
                {
                    CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    if (Interlocked.Increment(ref deadlines) == 2) { cleanupDeadline.TrySetResult(deadline); }
                    return deadline;
                });
            Task<ServiceResponse> start = StartServiceCoreAsync(controller, payload);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ServiceRequest request = new(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion);
            Task<ServiceResponse> cleanup = controller.HandleAsync(request, CancellationToken.None);
            try
            {
                Assert.IsFalse(cleanup.IsCompleted);
                CancellationTokenSource deadline = await cleanupDeadline.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await deadline.CancelAsync();
                ServiceResponse timedOut = await cleanup;
                Assert.IsFalse(timedOut.Succeeded);
                Assert.AreEqual(ServiceErrorCode.OperationTimedOut, timedOut.ErrorCode);
                Assert.AreNotEqual(CoreState.Stopped, controller.CoreState);
                Assert.AreEqual(timedOut, await controller.HandleAsync(request with { RecoveryOnly = true }, CancellationToken.None));
            }
            finally { release.TrySetResult(); }
            Assert.IsTrue((await start).Succeeded);
            ServiceResponse stopped = await controller.HandleAsync(new(Guid.NewGuid(), ServiceCommand.StopCore, ProtocolVersion: ServiceProtocol.CurrentVersion), CancellationToken.None);
            Assert.IsTrue(stopped.Succeeded, stopped.Error);
            Assert.AreEqual(CoreState.Stopped, stopped.Core);
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task ServicePreservesBusyAndDeadlineCodesThroughCachedDispatch()
    {
        string? executablePath = FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official pinned Mihomo is required for cached dispatch code coverage.");
            return;
        }

        (string root, AppPaths paths, string runtimeDirectory) = await CreateOfficialCoreFixtureAsync(executablePath);
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            int[] ports = LoopbackPortReservations.Allocate(2);
            int controllerPort = ports[0];
            int mixedPort = ports[1];
            string configurationPath = Path.Combine(runtimeDirectory, "deadline.yaml");
            await File.WriteAllTextAsync(configurationPath, BuildConflictConfiguration(controllerPort, mixedPort));
            ServiceCorePayload payload = new(configurationPath, runtimeDirectory, controllerPort, string.Empty, MixedPort: mixedPort);
            TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using ServiceRuntimeController controller = new(paths, managedUserSid: null,
                tunHealthProbe: new DisabledTunNetworkHealthProbe(), restoreOwnedProxyStates: static () => { },
                afterCoreStartForTest: async (_, token) =>
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }, operationTimeoutForTest: TimeSpan.FromSeconds(2));
            ServiceRequest firstRequest = new(Guid.NewGuid(), ServiceCommand.StartCore, JsonSerializer.Serialize(payload),
                ProtocolVersion: ServiceProtocol.CurrentVersion);
            Task<ServiceResponse> first = controller.HandleAsync(firstRequest, CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            ServiceResponse busy = await StartServiceCoreAsync(controller, payload);
            Assert.IsFalse(busy.Succeeded);
            Assert.AreEqual(ServiceErrorCode.OperationBusy, busy.ErrorCode);
            ServiceResponse timeout = await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(timeout.Succeeded);
            Assert.AreEqual(ServiceErrorCode.OperationTimedOut, timeout.ErrorCode);
            Assert.AreEqual(CoreState.Stopped, timeout.Core);
            ServiceResponse repeated = await controller.HandleAsync(firstRequest, CancellationToken.None);
            Assert.AreEqual(timeout, repeated, "A retry must observe the same typed cached result.");
            Assert.IsNull(repeated.RuntimeBinding);
        }, async () =>
        {
            await DeleteTemporaryDirectoryAsync(root);
        });
    }
}
