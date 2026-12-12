using System.Security.Cryptography;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Testing;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class OfficialMihomoStartupCancellationTests
{
    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task LocalStartupCancellationAfterProxyCommitRestoresOriginalProxy()
    {
        string? executablePath = OfficialMihomoTestSupport.FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive("Official Mihomo payload not found. Set CLASHTRAY_MIHOMO_PATH to run this test.");
            return;
        }

        ManagedCoreVerifier.ValidateWindowsAmd64Executable(executablePath);
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            paths.EnsureDirectories();
            Directory.CreateDirectory(paths.CoreRoot);
            File.Copy(executablePath, paths.ManagedCoreExecutable);
            string executableSha256;
            await using (FileStream executable = File.OpenRead(paths.ManagedCoreExecutable))
            {
                executableSha256 = Convert.ToHexString(await SHA256.HashDataAsync(executable));
            }

            ManagedCoreMetadata metadata = new(
                BundledMihomo.Version,
                new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{BundledMihomo.Version}/mihomo-windows-amd64-{BundledMihomo.Version}.zip"),
                OfficialMihomoTestSupport.PinnedArchiveSha256,
                executableSha256);
            await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(metadata));
            int[] ports = LoopbackPortReservations.Allocate(4);
            AppSettings settings = new(
                ControllerPort: ports[0], HttpPort: ports[1], SocksPort: ports[2], MixedPort: ports[3],
                SystemProxyEnabled: true, TunEnabled: false);
            await new SettingsStore(paths).SaveAsync(settings);
            ProxyRegistryState original = new(0, null, null, "https://pac.example.test/original.pac", 1);
            MemoryProxyRegistry registry = new(original);
            using CancellationTokenSource startupCancellation = new();
            SystemProxyManager proxy = new(paths, registry, () => startupCancellation.Cancel());
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, systemProxy: proxy);
            await runtime.InitializeAsync();
            string sourcePath = Path.Combine(root, "minimal.yaml");
            await File.WriteAllTextAsync(sourcePath,
                "proxies: []\nproxy-groups: []\nrules:\n  - MATCH,DIRECT\ntun:\n  enable: false\n");
            await runtime.ImportLocalConfigurationAsync(sourcePath, "startup-cancellation");

            await Assert.ThrowsAsync<OperationCanceledException>(() => runtime.StartCoreAsync(startupCancellation.Token));

            Assert.IsTrue(startupCancellation.IsCancellationRequested);
            Assert.AreEqual(1, registry.EnableWriteCount, "Cancellation must occur after the production proxy manager committed enable.");
            Assert.AreEqual(CoreState.Stopped, runtime.Snapshot.Core.State);
            Assert.IsNull(runtime.ActiveRuntimeBinding, "The cancelled local child must lose its running binding.");
            Assert.AreEqual(original, registry.State, "Restore the complete original proxy state after stopping the cancelled core.");
            Assert.AreEqual(1, registry.RestoreWriteCount);
            Assert.AreEqual(SystemProxyState.Off, proxy.State);
            Assert.AreEqual(SystemProxyState.Off, runtime.Snapshot.SystemProxy);
            Assert.IsTrue(runtime.Settings.SystemProxyEnabled, "Core-loss cleanup must retain the enabled preference.");
            Assert.IsFalse(File.Exists(paths.ProxyBackupFile));
            Assert.IsFalse(File.Exists(paths.ProxyOwnershipFile));
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task SubscriptionRulesReloadInTheSameManagedProcessAndPreserveListeners()
    {
        string? executable = OfficialMihomoTestSupport.FindMihomoExecutable();
        if (executable is null) { Assert.Inconclusive("Official Mihomo payload not found."); return; }
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CoreRoot);
        File.Copy(executable, paths.ManagedCoreExecutable);
        await using (FileStream stream = File.OpenRead(paths.ManagedCoreExecutable))
        {
            ManagedCoreMetadata metadata = new(BundledMihomo.Version,
                new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{BundledMihomo.Version}/mihomo-windows-amd64-{BundledMihomo.Version}.zip"),
                OfficialMihomoTestSupport.PinnedArchiveSha256, Convert.ToHexString(await SHA256.HashDataAsync(stream)));
            await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(metadata));
        }
        int[] ports = LoopbackPortReservations.Allocate(4);
        await new SettingsStore(paths).SaveAsync(new AppSettings(ControllerPort: ports[0], HttpPort: ports[1],
            SocksPort: ports[2], MixedPort: ports[3]));
        using RefreshHandler handler = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, subscriptionHttpMessageHandler: handler);
        await runtime.InitializeAsync();
        ConfigurationProfile subscription = await runtime.ImportSubscriptionAsync(new Uri("https://example.invalid/profile"));
        await runtime.StartCoreAsync();
        CoreRuntimeBinding before = runtime.ActiveRuntimeBinding ?? throw new AssertFailedException(runtime.Snapshot.ErrorMessage ?? "Missing core binding");
        using HttpClient client = new();
        MihomoApiClient api = new(client, new Uri($"http://127.0.0.1:{ports[0]}/"), string.Empty);
        handler.Action = "REJECT";
        await runtime.RefreshSubscriptionAsync(subscription);
        Assert.AreEqual(before.InstanceId, runtime.ActiveRuntimeBinding?.InstanceId);
        Assert.AreEqual(before.ProcessId, runtime.ActiveRuntimeBinding?.ProcessId);
        Assert.IsTrue(runtime.IsCoreHealthConfirmedForTesting);
        using JsonDocument rules = await api.GetRulesAsync();
        Assert.AreEqual("REJECT", rules.RootElement.GetProperty("rules")[0].GetProperty("proxy").GetString());
        using JsonDocument config = await api.GetConfigurationAsync(false);
        Assert.IsFalse(MihomoDataParser.ParseTunEnabled(config));
        Assert.AreEqual(ports[3], MihomoDataParser.ParseListenerPorts(config).Mixed);
        Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        handler.Mode = "direct";
        await runtime.RefreshSubscriptionAsync(subscription);
        Assert.AreNotEqual(before.InstanceId, runtime.ActiveRuntimeBinding?.InstanceId);
        Assert.AreEqual(CoreState.Running, runtime.Snapshot.Core.State);
        await runtime.StopCoreAsync();
    }

    private sealed class RefreshHandler : HttpMessageHandler
    {
        public string Action { get; set; } = "DIRECT";
        public string Mode { get; set; } = "rule";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"mode: {Mode}\nexternal-controller: 0.0.0.0:9999\nmixed-port: 12345\ntun:\n  enable: true\nproxies: []\nproxy-groups: []\nrules:\n  - MATCH,{Action}\n")
            });
    }

    private sealed class MemoryProxyRegistry(ProxyRegistryState initial) : ISystemProxyRegistry
    {
        public ProxyRegistryState State { get; private set; } = initial;
        public int EnableWriteCount { get; private set; }
        public int RestoreWriteCount { get; private set; }
        public ProxyRegistryState ReadCurrentState() => State;
        public void SetProxyEnable(int value)
        {
            EnableWriteCount++;
            State = State with { ProxyEnable = value };
        }
        public void SetProxyServer(string? value) => State = State with { ProxyServer = value };
        public void SetProxyOverride(string? value) => State = State with { ProxyOverride = value };
        public void WriteState(ProxyRegistryState state)
        {
            RestoreWriteCount++;
            State = state;
        }
    }
}
