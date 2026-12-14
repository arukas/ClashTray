using ClashTray.Testing;
using System.Diagnostics;
using System.Net;
using ClashTray.Contracts;
using ClashTray.Service;
using System.Security.Cryptography;
using System.Text.Json;
using ClashTray.Core;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class OfficialMihomoUpdaterTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task CoreUpdaterInstallsPinnedOfficialArchiveIntoIsolatedPaths()
    {
        string? archivePath = OfficialMihomoTestSupport.FindVerifiedMihomoArchive();
        if (archivePath is null)
        {
            Assert.Inconclusive("A verified pinned official Mihomo archive was not supplied.");
            return;
        }

        string root = TestFixtureDirectory.Create();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archiveUri = $"https://github.com/MetaCubeX/mihomo/releases/download/{BundledMihomo.Version}/mihomo-windows-amd64-{BundledMihomo.Version}.zip";
        CoreUpdateManifest manifest = new(BundledMihomo.Version, new Uri(archiveUri), OfficialMihomoTestSupport.PinnedArchiveSha256);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using OfficialArchiveHandler handler = new(archivePath);
            using HttpClient httpClient = new(handler, disposeHandler: false);
            using CoreUpdater updater = new(paths, httpClient);

            string installedPath = await updater.DownloadAndInstallAsync(manifest);

            Assert.AreEqual(paths.ManagedCoreExecutable, installedPath);
            Assert.IsTrue(File.Exists(paths.ManagedCoreExecutable));
            Assert.IsTrue(File.Exists(paths.ManagedCoreMetadata));
            ManagedCoreMetadata metadata = JsonSerializer.Deserialize<ManagedCoreMetadata>(
                await File.ReadAllTextAsync(paths.ManagedCoreMetadata),
                JsonOptions)
                ?? throw new InvalidDataException("Official updater integration produced no metadata.");
            Assert.AreEqual(BundledMihomo.Version, metadata.Version);
            Assert.AreEqual(manifest.DownloadUri, metadata.DownloadUri);
            Assert.IsTrue(metadata.ArchiveSha256.Equals(OfficialMihomoTestSupport.PinnedArchiveSha256, StringComparison.OrdinalIgnoreCase));
            ManagedCoreVerifier.ValidateWindowsAmd64Executable(paths.ManagedCoreExecutable);
            await ManagedCoreVerifier.ValidateAsync(paths);
            await using FileStream installed = File.OpenRead(paths.ManagedCoreExecutable);
            string installedSha256 = Convert.ToHexString(await SHA256.HashDataAsync(installed));
            Assert.IsTrue(metadata.ExecutableSha256.Equals(installedSha256, StringComparison.OrdinalIgnoreCase));
        });
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task OfficialServiceHealthCheckControlsBothFirstInstallAndUpgradeCommit()
    {
        string? archive = OfficialMihomoTestSupport.FindVerifiedMihomoArchive();
        if (archive is null) { Assert.Inconclusive("A verified pinned official archive is required."); return; }

        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        bool rejectCandidate = false;
        int validations = 0;
        using OfficialArchiveHandler handler = new(archive);
        using HttpClient client = new(handler, disposeHandler: false);
        await using MihomoProcessManager manager = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), null,
            startInfo =>
            {
                validations++;
                if (rejectCandidate)
                {
                    string config = Directory.EnumerateFiles(paths.MihomoWorkingDirectory, "core-healthcheck-*.yaml").Single();
                    File.WriteAllText(config, "mixed-port: [");
                }
                return new Process { StartInfo = startInfo };
            });
        await using ServiceCoreUpdateHandler service = new(paths, manager, client, null);
        string version = BundledMihomo.Version;
        ServiceCoreUpdatePayload payload = new(version,
            new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{version}/mihomo-windows-amd64-{version}.zip"),
            OfficialMihomoTestSupport.PinnedArchiveSha256);
        int installed = 0;
        foreach (bool reject in new[] { true, false, false, true })
        {
            rejectCandidate = reject;
            ServiceCoreUpdateResult preparation = await service.PrepareAsync(payload, CancellationToken.None);
            Assert.AreEqual(installed > 0, File.Exists(paths.ManagedCoreExecutable));
            Assert.IsFalse((await service.InstallAsync(Guid.NewGuid(), CancellationToken.None)).Succeeded);
            Guid id = Guid.Parse(preparation.Path!);
            ServiceCoreUpdateResult result = await service.InstallAsync(id, CancellationToken.None);
            Assert.IsFalse((await service.InstallAsync(id, CancellationToken.None)).Succeeded);
            Assert.AreEqual(!reject, result.Succeeded, result.Error);
            if (!reject) { installed++; }
            Assert.AreEqual(installed > 0, File.Exists(paths.ManagedCoreExecutable));
            Assert.AreEqual(installed > 0 ? version : null, ManagedCoreVerifier.TryReadInstalledVersion(paths));
            Assert.AreEqual(installed > 1, File.Exists(paths.ManagedCoreExecutable + ".previous"));
            Assert.AreEqual(installed > 1, File.Exists(paths.ManagedCoreMetadata + ".previous"));
            Assert.AreEqual(CoreState.Stopped, manager.State);
            Assert.IsFalse(Directory.EnumerateFiles(paths.MihomoWorkingDirectory, "core-healthcheck-*.yaml").Any());
        }
        Assert.AreEqual(4, validations);
        Assert.IsTrue((await service.RollbackAsync(CancellationToken.None)).Succeeded);
        await ManagedCoreVerifier.ValidateAsync(paths);
    }

    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task OfficialCoreKeepsItsProcessThroughPreparationAndInstallRequiresShutdown()
    {
        string? archive = OfficialMihomoTestSupport.FindVerifiedMihomoArchive();
        if (archive is null) { Assert.Inconclusive("A verified pinned official archive is required."); return; }
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        using OfficialArchiveHandler handler = new(archive);
        using HttpClient client = new(handler, disposeHandler: false);
        await using MihomoProcessManager manager = new();
        await using ServiceCoreUpdateHandler service = new(paths, manager, client, null);
        string version = BundledMihomo.Version;
        ServiceCoreUpdatePayload payload = new(version,
            new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{version}/mihomo-windows-amd64-{version}.zip"),
            OfficialMihomoTestSupport.PinnedArchiveSha256);
        ServiceCoreUpdateResult first = await service.PrepareAsync(payload, CancellationToken.None);
        Assert.IsTrue((await service.InstallAsync(Guid.Parse(first.Path!), CancellationToken.None)).Succeeded);
        string configuration = Path.Combine(paths.MihomoWorkingDirectory, "active.yaml");
        await File.WriteAllTextAsync(configuration, "mode: direct\nlog-level: silent\n");
        MihomoProcessOptions options = new(paths.ManagedCoreExecutable, configuration, paths.MihomoWorkingDirectory, paths.ExternalUiRoot);
        Assert.IsTrue(await manager.ValidateAsync(options));
        await manager.StartAsync(options);
        Assert.IsTrue(manager.TryMarkReady(manager.Generation));
        LocalCoreProcessIdentity? original = manager.CaptureRunningProcessIdentity();
        Assert.IsNotNull(original);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => service.PrepareAsync(
            payload with { Sha256 = new string('0', 64) }, CancellationToken.None));
        Assert.AreEqual(original, manager.CaptureRunningProcessIdentity());
        ServiceCoreUpdateResult prepared = await service.PrepareAsync(payload, CancellationToken.None);
        Guid id = Guid.Parse(prepared.Path!);
        Assert.IsFalse((await service.InstallAsync(id, CancellationToken.None)).Succeeded);
        Assert.AreEqual(original, manager.CaptureRunningProcessIdentity());
        Assert.AreEqual(CoreState.Running, manager.State);
        Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable + ".previous"));
        await manager.StopAsync();
        Assert.IsTrue((await service.InstallAsync(id, CancellationToken.None)).Succeeded);
        Assert.IsTrue(File.Exists(paths.ManagedCoreExecutable + ".previous"));
    }

    private sealed class OfficialArchiveHandler(string archivePath) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            FileStream stream = File.OpenRead(archivePath);
            StreamContent content = new(stream);
            content.Headers.ContentLength = stream.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
