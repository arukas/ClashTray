using System.Net;
using System.Net.Sockets;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class CoreStartupPlanTests
{
    [TestMethod]
    public async Task LocalRetriesRebuildTheYamlWhileServiceKeepsTheRequestedPorts()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "user"), Path.Combine(root, "service"));
            paths.EnsureDirectories();
            string source = Path.Combine(root, "source.yaml");
            await File.WriteAllTextAsync(source, "proxies: []\n");
            using TcpListener occupied = new(IPAddress.Loopback, 0);
            occupied.Start();
            AppSettings settings = RuntimeTestHelpers.CreatePortSafeSettings() with
            {
                ControllerPort = ((IPEndPoint)occupied.LocalEndpoint).Port,
                ControllerPortConflictPolicy = ControllerPortConflictPolicy.Fixed
            };
            CoreStartupPlan plan = await CoreStartupPlan.PrepareAsync(
                paths, settings, paths.ManagedCoreExecutable, source, useAvailableControllerPortOnce: true, CancellationToken.None);
            int first = plan.LocalControllerPort;
            Assert.AreNotEqual(settings.ControllerPort, first);
            StringAssert.Contains(await File.ReadAllTextAsync(plan.LocalProcess.ConfigurationPath), $"external-controller: 127.0.0.1:{first}", StringComparison.Ordinal);
            await plan.SelectLocalPortAsync(CancellationToken.None);
            Assert.AreNotEqual(first, plan.LocalControllerPort);
            Assert.AreNotEqual(settings.ControllerPort, plan.LocalControllerPort);
            StringAssert.Contains(await File.ReadAllTextAsync(plan.LocalProcess.ConfigurationPath), $"external-controller: 127.0.0.1:{plan.LocalControllerPort}", StringComparison.Ordinal);
            Assert.AreEqual(paths.ExternalUiRoot, plan.LocalProcess.ExternalUiDirectory);
            Assert.AreEqual(plan.LocalProcess.ConfigurationPath, plan.ServicePayload.ConfigurationPath);
            Assert.AreEqual(settings.ControllerPort, plan.ServicePayload.ControllerPort);
            Assert.AreEqual(settings.MixedPort, plan.ServicePayload.MixedPort);
            Assert.AreEqual(ControllerPortConflictPolicy.Fixed, plan.ServicePayload.ControllerPortConflictPolicy);
            Assert.IsTrue(plan.ServicePayload.UseAvailableControllerPortOnce);
        });
    }
}
