using ClashTray.Testing;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Service;
using System.Text.Json;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class BoundaryTests
{
    private static ServiceRuntimeController CreateIsolatedController(AppPaths? paths = null) =>
        new ServiceRuntimeController(
            paths,
            managedUserSid: null,
            tunHealthProbe: null,
            restoreOwnedProxyStates: static () => { });
    [TestMethod]
    public void CoreStateIncludesExplicitLifecycleStates()
    {
        Assert.IsTrue(Enum.IsDefined(CoreState.Starting));
        Assert.IsTrue(Enum.IsDefined(CoreState.Restarting));
        Assert.IsTrue(Enum.IsDefined(CoreState.Failed));
    }

    [TestMethod]
    [DataRow(2)]
    [DataRow(3)]
    public async Task ServiceProtocolFourRejectsOlderPeersAndReportsNoUnconfirmedBinding(int oldVersion)
    {
        Assert.AreEqual(4, ServiceProtocol.CurrentVersion);
        await using ServiceRuntimeController controller = CreateIsolatedController();

        ServiceResponse oldPeer = await controller.HandleAsync(
            new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: oldVersion),
            CancellationToken.None);
        ServiceResponse stopped = await controller.HandleAsync(
            new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion),
            CancellationToken.None);

        Assert.IsFalse(oldPeer.Succeeded);
        Assert.AreEqual(ServiceProtocol.CurrentVersion, oldPeer.ProtocolVersion);
        Assert.IsTrue(stopped.Succeeded);
        Assert.IsNull(stopped.RuntimeBinding);
    }

    [TestMethod]
    public async Task ServiceRequestIdJoinsSameObservationAndRejectsPayloadReuse()
    {
        await using ServiceRuntimeController controller = CreateIsolatedController();
        Guid requestId = Guid.NewGuid();
        ServiceRequest request = new(requestId, ServiceCommand.GetStatus, ProtocolVersion: ServiceProtocol.CurrentVersion);

        Task<ServiceResponse> firstTask = controller.HandleAsync(request, CancellationToken.None);
        Task<ServiceResponse> secondTask = controller.HandleAsync(request, CancellationToken.None);
        ServiceResponse[] responses = await Task.WhenAll(firstTask, secondTask);

        Assert.AreEqual(requestId, responses[0].RequestId);
        Assert.AreEqual(requestId, responses[1].RequestId);
        Assert.AreEqual(ServiceProtocol.CurrentVersion, responses[0].ProtocolVersion);
        Assert.AreEqual(ServiceDispatchState.Completed, responses[0].DispatchState);
        Assert.IsTrue(responses[0].Succeeded);

        ServiceResponse conflict = await controller.HandleAsync(
            new ServiceRequest(requestId, ServiceCommand.GetStatus, "{}", ProtocolVersion: ServiceProtocol.CurrentVersion),
            CancellationToken.None);

        Assert.IsFalse(conflict.Succeeded);
        StringAssert.Contains(conflict.Error, "请求 ID 已用于不同的命令", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ServiceRejectsRequestWithoutProtocolVersion()
    {
        await using ServiceRuntimeController controller = CreateIsolatedController();
        // A legacy peer omits the version field, which deserializes to 0; the
        // service must reject it explicitly instead of assuming compatibility.
        ServiceResponse response = await controller.HandleAsync(
            new ServiceRequest(Guid.NewGuid(), ServiceCommand.GetStatus),
            CancellationToken.None);

        Assert.IsFalse(response.Succeeded);
        StringAssert.Contains(response.Error, "协议版本", StringComparison.Ordinal);
        Assert.AreEqual(ServiceProtocol.CurrentVersion, response.ProtocolVersion);
    }

    [TestMethod]
    public void ServiceCoreUpdateBoundaryRejectsUnapprovedReleaseUrl()
    {
        ServiceCoreUpdatePayload payload = new(
            "v1.19.31",
            new Uri("https://github.com/fake-owner/fake-repo/raw/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip"),
            string.Empty);

        Assert.ThrowsExactly<ArgumentException>(() => ServiceRuntimeController.ValidateCoreUpdatePayload(payload));
    }
    [TestMethod]
    [DataRow("test-secret")]
    [DataRow("")]
    public async Task TunCommandCannotTargetControllerWithoutRunningCore(string secret)
    {
        await using ServiceRuntimeController controller = CreateIsolatedController();
        ServiceRequest request = new ServiceRequest(
            Guid.NewGuid(),
            ServiceCommand.EnableTun,
            JsonSerializer.Serialize(new ServiceTunPayload(9090, secret, true)),
            ProtocolVersion: ServiceProtocol.CurrentVersion);

        ServiceResponse response = await controller.HandleAsync(request, CancellationToken.None);

        Assert.IsFalse(response.Succeeded);
        Assert.AreEqual(CoreState.Stopped, response.Core);
        StringAssert.Contains(response.Error, "核心尚未运行", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task StoppedCoreRejectsBothTunDirectionsAcrossPayloadBoundaries()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        await using ServiceRuntimeController controller = CreateIsolatedController(paths);
        foreach (ServiceCommand command in new[] { ServiceCommand.EnableTun, ServiceCommand.DisableTun })
        {
            foreach (int port in new[] { 0, 1, 9090, 65535, 65536 })
            {
                for (int flags = 0; flags < 4; flags++)
                {
                    bool enabled = (flags & 1) != 0;
                    ServiceTunPayload payload = new(port, (flags & 2) == 0 ? "" : "fixture", enabled);
                    ServiceRequest request = new(Guid.NewGuid(), command, JsonSerializer.Serialize(payload), ServiceProtocol.CurrentVersion);
                    ServiceResponse result = await controller.HandleAsync(request, CancellationToken.None);
                    bool valid = port is >= 1 and <= 65535 && enabled == (command == ServiceCommand.EnableTun);
                    Assert.IsFalse(result.Succeeded);
                    Assert.AreEqual(CoreState.Stopped, result.Core);
                    StringAssert.Contains(result.Error, valid ? "核心尚未运行" : "请求参数无效", StringComparison.Ordinal);
                }
            }
        }
    }

    [TestMethod]
    public async Task OnlyManagedYamlAndWorkingDirectoryPairsReachCoreVerification()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        paths.EnsureDirectories();
        string managed = paths.MihomoWorkingDirectory;
        string[] roots = [managed, managed + "-copy", Path.Combine(managed, "child"), paths.LocalRoot];
        foreach (string root in roots) { Directory.CreateDirectory(root); }
        await using ServiceRuntimeController controller = CreateIsolatedController(paths);
        foreach (string working in roots)
        {
            foreach (string folder in roots)
            {
                foreach (string extension in new[] { ".yml", ".yaml", ".yaml.txt" })
                {
                    string file = Path.Combine(folder, "fixture" + extension);
                    await File.WriteAllTextAsync(file, "rules: []\n");
                    ServiceCorePayload payload = new(file, working, 9090, "");
                    ServiceRequest request = new(Guid.NewGuid(), ServiceCommand.StartCore,
                        JsonSerializer.Serialize(payload), ServiceProtocol.CurrentVersion);
                    ServiceResponse result = await controller.HandleAsync(request, CancellationToken.None);
                    Assert.IsFalse(result.Succeeded);
                    bool valid = folder == managed && working == managed && extension != ".yaml.txt";
                    StringAssert.Contains(result.Error, valid ? "受管 Mihomo 核心校验失败" : "不受信任的核心路径", StringComparison.Ordinal);
                    Assert.IsNull(result.RuntimeBinding);
                }
            }
        }
    }

    [TestMethod]
    public async Task ServiceRejectsCoreOutsideManagedProgramDataLocation()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string runtimeDirectory = Path.Combine(paths.RuntimeRoot, "mihomo");
        Directory.CreateDirectory(runtimeDirectory);
        string configurationPath = Path.Combine(runtimeDirectory, "active-config.yaml");
        await File.WriteAllTextAsync(configurationPath, "proxies: []\n");
        string localCore = Path.Combine(paths.LocalRoot, "core", "mihomo.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(localCore)!);
        File.Copy(Environment.ProcessPath!, localCore);

        await using ServiceRuntimeController controller = CreateIsolatedController(paths);
        ServiceRequest request = new ServiceRequest(
            Guid.NewGuid(),
            ServiceCommand.StartCore,
            JsonSerializer.Serialize(new ServiceCorePayload(
                configurationPath,
                runtimeDirectory,
                9090,
                string.Empty)),
            ProtocolVersion: ServiceProtocol.CurrentVersion);

        ServiceResponse response = await controller.HandleAsync(request, CancellationToken.None);

        Assert.IsFalse(response.Succeeded);
        StringAssert.Contains(response.Error, "受管 Mihomo 核心校验失败", StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ServiceRejectsManagedCoreWithUnapprovedSourceMetadata()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string runtimeDirectory = Path.Combine(paths.RuntimeRoot, "mihomo");
        Directory.CreateDirectory(runtimeDirectory);
        string configurationPath = Path.Combine(runtimeDirectory, "active-config.yaml");
        await File.WriteAllTextAsync(configurationPath, "proxies: []\n");
        Directory.CreateDirectory(paths.CoreRoot);
        File.Copy(Environment.ProcessPath!, paths.ManagedCoreExecutable);
        ManagedCoreMetadata metadata = new(
            "v0.0.0-test",
            new Uri("https://example.com/mihomo.zip"),
            new string('0', 64),
            new string('0', 64));
        await File.WriteAllTextAsync(
            paths.ManagedCoreMetadata,
            JsonSerializer.Serialize(metadata));

        await using ServiceRuntimeController controller = CreateIsolatedController(paths);
        ServiceRequest request = new ServiceRequest(
            Guid.NewGuid(),
            ServiceCommand.StartCore,
            JsonSerializer.Serialize(new ServiceCorePayload(
                configurationPath,
                runtimeDirectory,
                9090,
                string.Empty)),
            ProtocolVersion: ServiceProtocol.CurrentVersion);

        ServiceResponse response = await controller.HandleAsync(request, CancellationToken.None);

        Assert.IsFalse(response.Succeeded);
        StringAssert.Contains(response.Error, "受管 Mihomo 核心校验失败", StringComparison.Ordinal);
    }
}
