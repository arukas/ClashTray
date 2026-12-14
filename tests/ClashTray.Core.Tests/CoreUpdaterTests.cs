using ClashTray.Testing;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class CoreUpdaterTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void CoreUpdaterAcceptsCanonicalOfficialReleaseUri()
    {
        CoreUpdater.ValidateManifest(new CoreUpdateManifest(
            "v1.19.31",
            new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip"),
            string.Empty));
    }

    [TestMethod]
    public void CoreUpdaterAcceptsMatchingSemVerPrereleaseUri()
    {
        CoreUpdater.ValidateManifest(new CoreUpdateManifest(
            "v1.20.0-rc.1",
            new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.20.0-rc.1/mihomo-windows-amd64-v1.20.0-rc.1.zip"),
            string.Empty));
    }

    [TestMethod]
    public void CoreUpdaterRejectsNonCanonicalOfficialReleaseUris()
    {
        string[] invalidUris =
        [
            "https://github.com/example-untrusted-owner/example-repo/raw/refs/heads/main/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/ExampleOwner/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/blob/main/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-arm64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.exe",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/%6dihomo-windows-amd64-v1.19.31.zip",
            "https://github.com//MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://user@github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com:8443/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip?token=synthetic",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip?",
            "https://github.com:443/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            " http://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip#download",
            "https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31%2ezip"
        ];

        foreach (string downloadUri in invalidUris)
        {
            Assert.ThrowsExactly<ArgumentException>(() => CoreUpdater.ValidateManifest(new CoreUpdateManifest(
                "v1.19.31",
                new Uri(downloadUri, UriKind.Absolute),
                string.Empty)), downloadUri);
        }
    }

    [TestMethod]
    public void CoreUpdaterRejectsInvalidVersionsAgainstCanonicalUri()
    {
        foreach (string invalidVersion in new[] { "", "1.19.31", "v01.19.31", "v1.19.31+build.1", "v1.19.31-", "v1.19.31-rc.01" })
        {
            Assert.ThrowsExactly<ArgumentException>(() => CoreUpdater.ValidateManifest(new CoreUpdateManifest(
                invalidVersion,
                new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip"),
                string.Empty)), invalidVersion);
        }
    }
    [TestMethod]
    public async Task CoreUpdaterRejectsForeignRepositoryBeforeRequestAndLeavesInstalledStateUntouched()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CoreRoot);
        byte[] oldExecutable = await File.ReadAllBytesAsync(
            Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable."));
        await File.WriteAllBytesAsync(paths.ManagedCoreExecutable, oldExecutable);
        string oldExecutableSha256 = Convert.ToHexString(SHA256.HashData(oldExecutable));
        Uri oldUri = new("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.30.zip");
        ManagedCoreMetadata oldMetadata = new("v1.19.30", oldUri, new string('A', 64), oldExecutableSha256);
        await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(oldMetadata, JsonOptions));
        byte[] oldMetadataBytes = await File.ReadAllBytesAsync(paths.ManagedCoreMetadata);
        byte[] backupExecutable = "previous executable"u8.ToArray();
        byte[] backupMetadata = "previous metadata"u8.ToArray();
        await File.WriteAllBytesAsync(paths.ManagedCoreExecutable + ".previous", backupExecutable);
        await File.WriteAllBytesAsync(paths.ManagedCoreMetadata + ".previous", backupMetadata);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await ManagedCoreVerifier.ValidateAsync(paths);
            using CountingFailureHandler handler = new();
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());
            CoreUpdateManifest manifest = new(
                "v1.19.31",
                new Uri("https://github.com/example-untrusted-owner/example-repo/raw/refs/heads/main/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip"),
                new string('B', 64));

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => updater.DownloadAndInstallAsync(manifest));

            Assert.AreEqual(0, handler.RequestCount);
            CollectionAssert.AreEqual(oldExecutable, await File.ReadAllBytesAsync(paths.ManagedCoreExecutable));
            CollectionAssert.AreEqual(oldMetadataBytes, await File.ReadAllBytesAsync(paths.ManagedCoreMetadata));
            CollectionAssert.AreEqual(backupExecutable, await File.ReadAllBytesAsync(paths.ManagedCoreExecutable + ".previous"));
            CollectionAssert.AreEqual(backupMetadata, await File.ReadAllBytesAsync(paths.ManagedCoreMetadata + ".previous"));
        });
    }
    [TestMethod]
    public async Task CoreUpdaterAcceptsVerifiedWindowsAmd64Executable()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using ArchiveHandler handler = new ArchiveHandler(archiveBytes);
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());
            CoreUpdateManifest manifest = CreateManifest(archiveBytes);

            string installedPath = await updater.DownloadAndInstallAsync(manifest);

            Assert.AreEqual(paths.ManagedCoreExecutable, installedPath);
            Assert.IsTrue(File.Exists(installedPath));
            Assert.IsTrue(File.Exists(paths.ManagedCoreMetadata));
            await ManagedCoreVerifier.ValidateAsync(paths);
        });
    }

    [TestMethod]
    public async Task CoreUpdaterRejectsArchiveWithoutWindowsExecutable()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = archive.CreateEntry("mihomo.exe");
                using StreamWriter writer = new StreamWriter(await entry.OpenAsync());
                await writer.WriteAsync("not an executable");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using ArchiveHandler handler = new ArchiveHandler(archiveBytes);
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.DownloadAndInstallAsync(CreateManifest(archiveBytes)));
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable));
        });
    }

    [TestMethod]
    public async Task CoreUpdaterRejectsDuplicateOfficialArchiveExecutables()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using ArchiveHandler handler = new(archiveBytes);
            using HttpClient httpClient = new(handler, disposeHandler: false);
            using CoreUpdater updater = new(paths, httpClient, null, new FixtureUpdatePermissions());

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.DownloadAndInstallAsync(CreateManifest(archiveBytes)));
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable));
            Assert.IsFalse(File.Exists(paths.ManagedCoreMetadata));
        });
    }
    [TestMethod]
    public async Task CoreUpdaterRejectsOversizedArchiveBeforeDownloadingBody()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using OversizedArchiveHandler handler = new OversizedArchiveHandler();
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());

            const long limit = 128L * 1024 * 1024;
            foreach (long length in new[] { limit - 1, limit, limit + 1, (long)int.MaxValue + 1, long.MaxValue })
            {
                handler.DeclaredLength = length;
                handler.BodyRead = false;
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.DownloadAndInstallAsync(CreateManifest([])));
                // The tiny malformed body must reach checksum verification only for admissible lengths.
                Assert.AreEqual(length <= limit, handler.BodyRead, $"Content-Length={length}");
                Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable));
                Assert.IsFalse(File.Exists(paths.ManagedCoreMetadata));
            }
        });
    }

    [TestMethod]
    public async Task CoreUpdaterRollsBackToPreviousVerifiedInstall()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using MutableArchiveHandler handler = new MutableArchiveHandler(archiveBytes);
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());

            await updater.DownloadAndInstallAsync(CreateManifest(archiveBytes, "v1.0.0"));
            await updater.DownloadAndInstallAsync(CreateManifest(archiveBytes, "v2.0.0"));

            await updater.RollbackLastInstallAsync();

            ManagedCoreMetadata metadata = JsonSerializer.Deserialize<ManagedCoreMetadata>(
                await File.ReadAllTextAsync(paths.ManagedCoreMetadata),
                JsonOptions)
                ?? throw new InvalidDataException("Rollback metadata is missing.");
            Assert.AreEqual("v1.0.0", metadata.Version);
            await ManagedCoreVerifier.ValidateAsync(paths);
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable + ".previous"));
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable + ".failed"));
        });
    }

    [TestMethod]
    public async Task CoreUpdaterRefusesToOverwriteUnknownCore()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CoreRoot);
        string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
        File.Copy(executablePath, paths.ManagedCoreExecutable);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using CoreUpdater updater = new CoreUpdater(paths, null, null, new FixtureUpdatePermissions());
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.DownloadAndInstallAsync(
                new CoreUpdateManifest(
                    "v0.0.0-test",
                    new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v0.0.0-test/mihomo-windows-amd64-v0.0.0-test.zip"),
                    new string('0', 64))));
        });
    }

    [TestMethod]
    public void CoreDiscoveryIgnoresUserWritableLocalCore()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string localCore = Path.Combine(paths.LocalRoot, "core", "mihomo.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(localCore)!);
        File.Copy(Environment.ProcessPath!, localCore);

        TestFixtureDirectory.Run(root, () =>
        {
            Assert.IsNull(new CoreDiscovery(paths).FindExecutable());
        });
    }

    [TestMethod]
    public async Task CoreUpdaterInstallsWithoutChecksumWhenManifestOmitsIt()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using ArchiveHandler handler = new ArchiveHandler(archiveBytes);
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());

            string installedPath = await updater.DownloadAndInstallAsync(CreateManifest(archiveBytes) with { Sha256 = "" });

            Assert.IsTrue(File.Exists(installedPath));
            ManagedCoreMetadata metadata = JsonSerializer.Deserialize<ManagedCoreMetadata>(
                await File.ReadAllTextAsync(paths.ManagedCoreMetadata),
                JsonOptions)
                ?? throw new InvalidDataException("Installed metadata is missing.");
            Assert.AreEqual(string.Empty, metadata.ArchiveSha256);
            await ManagedCoreVerifier.ValidateAsync(paths);
        });
    }

    [TestMethod]
    public async Task CoreUpdaterRejectsChecksumMismatchWhenProvided()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string archivePath = Path.Combine(root, "mihomo.zip");

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            using (ZipArchive archive = await ZipFile.OpenAsync(archivePath, ZipArchiveMode.Create))
            {
                await archive.CreateEntryFromFileAsync(executablePath, "mihomo-windows-amd64.exe");
            }

            byte[] archiveBytes = await File.ReadAllBytesAsync(archivePath);
            using ArchiveHandler handler = new ArchiveHandler(archiveBytes);
            using HttpClient httpClient = new HttpClient(handler, disposeHandler: false);
            using CoreUpdater updater = new CoreUpdater(paths, httpClient, null, new FixtureUpdatePermissions());

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.DownloadAndInstallAsync(
                CreateManifest(archiveBytes) with { Sha256 = new string('0', 64) }));
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable));
        });
    }

    [TestMethod]
    public async Task ManagedCoreVerifierIgnoresExecutableHashDrift()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.CoreRoot);

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string executablePath = Environment.ProcessPath ?? throw new InvalidOperationException("Test process path is unavailable.");
            File.Copy(executablePath, paths.ManagedCoreExecutable);
            ManagedCoreMetadata metadata = new(
                "v0.0.0-test",
                new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v0.0.0-test/mihomo-windows-amd64-v0.0.0-test.zip"),
                string.Empty,
                new string('0', 64));
            await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(metadata, JsonOptions));

            await ManagedCoreVerifier.ValidateAsync(paths);
            Assert.AreEqual("v0.0.0-test", ManagedCoreVerifier.TryReadInstalledVersion(paths));
        });
    }

    [TestMethod]
    public void ManagedCoreVersionFallsBackToNullWithoutMetadata()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();

        TestFixtureDirectory.Run(root, () =>
        {
            Assert.IsNull(ManagedCoreVerifier.TryReadInstalledVersion(paths));
        });
    }

    [TestMethod]
    [DataRow("lock-core")]
    [DataRow("lock-manifest")]
    [DataRow("lock-previous-core")]
    [DataRow("lock-previous-manifest")]
    [DataRow("permissions")]
    public async Task InterruptedUpgradePreservesBothPreviouslyInstalledGenerations(string failure)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        using MutableArchiveHandler handler = new([]);
        using HttpClient client = new(handler);
        FailingPermissionPolicy policy = new();
        using CoreUpdater updater = new(paths, client, null, policy);
        async Task Install(int version)
        {
            handler.ArchiveBytes = await CreateArchiveAsync((byte)version);
            await updater.DownloadAndInstallAsync(CreateManifest(handler.ArchiveBytes, $"v1.0.{version}"));
        }
        await Install(1);
        await Install(2);
        string[] files = [paths.ManagedCoreExecutable, paths.ManagedCoreMetadata,
            paths.ManagedCoreExecutable + ".previous", paths.ManagedCoreMetadata + ".previous"];
        string[] before = files.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
        string? locked = failure switch
        {
            "lock-core" => files[0], "lock-manifest" => files[1],
            "lock-previous-core" => files[2], "lock-previous-manifest" => files[3], _ => null
        };
        policy.Fail = failure == "permissions";
        using (FileStream? held = locked is null ? null : File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => Install(3));
        }
        policy.Fail = false;
        using CoreUpdater reopened = new(paths, client, null, policy);
        for (int i = 0; i < files.Length; i++)
        {
            Assert.IsTrue(File.Exists(files[i]), files[i]);
            Assert.AreEqual(before[i], Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(files[i]))), files[i]);
        }
        await reopened.RollbackLastInstallAsync();
        Assert.AreEqual("v1.0.1", ManagedCoreVerifier.TryReadInstalledVersion(paths));
        Assert.AreEqual(before[2], Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(files[0]))));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task CandidateHealthFailureAndCancellationKeepEveryInstalledGeneration(int priorInstalls)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        byte[] bytes = await CreateArchiveAsync();
        using ArchiveHandler handler = new(bytes);
        using HttpClient client = new(handler);
        using CoreUpdater updater = new(paths, client, null, new FixtureUpdatePermissions());
        for (int version = 1; version <= priorInstalls; version++)
        {
            await updater.DownloadAndInstallAsync(CreateManifest(bytes, $"v1.0.{version}"));
        }
        string[] files = [paths.ManagedCoreExecutable, paths.ManagedCoreMetadata,
            paths.ManagedCoreExecutable + ".previous", paths.ManagedCoreMetadata + ".previous"];
        string?[] Snapshot() => files.Select(path => File.Exists(path)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null).ToArray();
        string?[] before = Snapshot();
        foreach (bool cancel in new[] { false, true })
        {
            using CancellationTokenSource lifetime = new();
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CoreUpdateManifest manifest = CreateManifest(bytes, "v1.0.3");
            Task<string> writer = updater.DownloadAndInstallAsync(manifest, async token =>
            {
                entered.SetResult();
                await resume.Task.WaitAsync(token);
                throw new InvalidDataException("Unhealthy fixture");
            }, lifetime.Token);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNull(ManagedCoreVerifier.TryReadInstalledVersion(paths));
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ManagedCoreVerifier.ValidateAsync(paths));
                using CoreUpdater contender = new(paths, client, null, new FixtureUpdatePermissions());
                using CancellationTokenSource other = new();
                Task<string> waiting = contender.DownloadAndInstallAsync(manifest, other.Token);
                Assert.IsFalse(waiting.IsCompleted);
                await other.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
                if (cancel) { await lifetime.CancelAsync(); }
            }
            finally
            {
                resume.TrySetResult();
            }
            if (cancel) { await Assert.ThrowsAsync<OperationCanceledException>(() => writer); }
            else { await Assert.ThrowsExactlyAsync<InvalidDataException>(() => writer); }
            CollectionAssert.AreEqual(before, Snapshot());
            Assert.IsFalse(CoreUpdateTransaction.IsPending(paths));
        }
    }

    [TestMethod]
    [DataRow("mihomo.exe")]
    [DataRow("manifest.json")]
    public async Task PreparationKeepsInstalledCoreReadableAndRejectsChangedCandidateBeforeExecution(string file)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        byte[] bytes = await CreateArchiveAsync();
        using ArchiveHandler handler = new(bytes);
        using HttpClient client = new(handler);
        using CoreUpdater updater = new(paths, client, null, new FixtureUpdatePermissions());
        await updater.DownloadAndInstallAsync(CreateManifest(bytes, "v1.0.0"));
        await using CoreUpdater.PreparedCoreUpdate prepared = await updater.PrepareAsync(
            CreateManifest(bytes, "v2.0.0"), CancellationToken.None);
        Assert.IsFalse(CoreUpdateTransaction.IsPending(paths));
        await ManagedCoreVerifier.ValidateAsync(paths);
        Assert.AreEqual("v1.0.0", ManagedCoreVerifier.TryReadInstalledVersion(paths));
        Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable + ".previous"));
        string staged = Path.Combine(prepared.Transaction.StagingDirectory, file);
        await File.AppendAllTextAsync(staged, " ");
        bool executed = false;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => updater.InstallAsync(prepared, _ =>
        {
            executed = true;
            return Task.CompletedTask;
        }, CancellationToken.None));
        Assert.IsFalse(executed);
        Assert.AreEqual("v1.0.0", ManagedCoreVerifier.TryReadInstalledVersion(paths));
        Assert.IsFalse(CoreUpdateTransaction.IsPending(paths));
    }

    [TestMethod]
    [DataRow("first", 2)]
    [DataRow("upgrade", 4)]
    [DataRow("rollback", 4)]
    public async Task EveryInterruptedFileChangeCanBeRecoveredTwice(string operation, int writes)
    {
        for (int completed = 0; completed <= writes; completed++)
        {
            for (int restored = 0; restored <= completed; restored++)
            {
                await using TestFixtureDirectory fixture = new();
                AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
                Directory.CreateDirectory(paths.CoreRoot);
                string[] files = [paths.ManagedCoreExecutable, paths.ManagedCoreMetadata,
                    paths.ManagedCoreExecutable + ".previous", paths.ManagedCoreMetadata + ".previous"];
                string pending = Path.Combine(paths.CoreRoot, "change-pending");
                await using (CoreUpdateTransaction writer = await CoreUpdateTransaction.OpenAsync(paths, CancellationToken.None))
                {
                    Directory.CreateDirectory(pending);
                    for (int i = 0; i < files.Length; i++)
                    {
                        if (operation != "first") { await File.WriteAllTextAsync(files[i], $"original {i}"); }
                        if (i >= completed) { continue; }
                        if (operation == "rollback" && i >= 2) { writer.Remove(files[i]); }
                        else
                        {
                            string next = Path.Combine(fixture.Root, "candidate");
                            await File.WriteAllTextAsync(next, $"candidate {i}");
                            writer.Replace(files[i], next);
                        }
                    }
                }
                // Model termination a second time, after a prefix of undo records has already been consumed.
                for (int i = 0; i < restored; i++)
                {
                    string undo = Path.Combine(pending, Path.GetFileName(files[i]));
                    if (operation == "first") { File.Delete(files[i]); File.Delete(undo + ".absent"); }
                    else { File.Move(undo, files[i], overwrite: true); }
                }
                for (int pass = 0; pass < 2; pass++)
                {
                    try { await CoreUpdateTransaction.RecoverIfPendingAsync(paths, CancellationToken.None); }
                    catch (IOException error)
                    {
                        Assert.Fail($"{operation} completed={completed} restored={restored}: {error.Message}; pending: {string.Join(", ", Directory.GetFileSystemEntries(pending).Select(Path.GetFileName))}");
                    }
                    for (int i = 0; i < files.Length; i++)
                    {
                        Assert.AreEqual(operation == "first" ? null : $"original {i}",
                            File.Exists(files[i]) ? await File.ReadAllTextAsync(files[i]) : null,
                            $"{operation} completed={completed} restored={restored} file={i}");
                    }
                    Assert.IsFalse(Directory.Exists(pending));
                }
            }
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CommitRenameDeterminesWhichGenerationSurvivesStartupCleanup(bool committed)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "program"));
        string changes = Path.Combine(paths.CoreRoot, committed ? "change-finished" : "change-pending");
        string scratch = Path.Combine(paths.CoreRoot, "change-stage");
        Directory.CreateDirectory(changes);
        Directory.CreateDirectory(scratch);
        string sentinel = Path.Combine(paths.CoreRoot, "unrelated.txt");
        await File.WriteAllTextAsync(sentinel, "keep");
        await File.WriteAllTextAsync(Path.Combine(scratch, "mihomo.zip"), "abandoned download");
        await File.WriteAllTextAsync(Path.Combine(changes, Path.GetFileName(paths.ManagedCoreExecutable)), "previous");
        await File.WriteAllTextAsync(paths.ManagedCoreExecutable, "candidate");
        // An absence marker can reach disk before the corresponding move on a first install.
        await File.WriteAllTextAsync(Path.Combine(changes, Path.GetFileName(paths.ManagedCoreMetadata) + ".absent"), "");
        if (committed) { await File.WriteAllTextAsync(paths.ManagedCoreMetadata, "candidate manifest"); }

        for (int pass = 0; pass < 2; pass++)
        {
            await CoreUpdateTransaction.RecoverIfPendingAsync(paths, CancellationToken.None);
            Assert.AreEqual(committed ? "candidate" : "previous", await File.ReadAllTextAsync(paths.ManagedCoreExecutable));
            Assert.AreEqual(committed, File.Exists(paths.ManagedCoreMetadata));
            Assert.IsFalse(Directory.Exists(changes));
            Assert.IsFalse(Directory.Exists(scratch));
            Assert.AreEqual("keep", await File.ReadAllTextAsync(sentinel));
        }
    }

    private sealed class FailingPermissionPolicy : ICoreUpdatePermissionPolicy
    {
        private readonly FixtureUpdatePermissions _permissions = new();
        public bool Fail { get; set; }
        public void PrepareDirectories(AppPaths paths, string? managedUserSid) => _permissions.PrepareDirectories(paths, managedUserSid);
        public void ProtectInstalledFiles(AppPaths paths, string? managedUserSid, bool protectDirectory)
        {
            if (Fail) { throw new IOException("Injected permissions failure"); }
            _permissions.ProtectInstalledFiles(paths, managedUserSid, protectDirectory);
        }
    }

    [TestMethod]
    public async Task OnlyCompleteX64ExecutableImagesPassArchitectureValidation()
    {
        await using TestFixtureDirectory fixture = new();
        string image = Environment.ProcessPath!;
        byte[] bytes = await File.ReadAllBytesAsync(image);
        ManagedCoreVerifier.ValidateWindowsAmd64Executable(image);
        string sample = Path.Combine(fixture.Root, "sample.bin");
        // The local test-host image supplies the actual layout and the Windows system DLL supplies a complete non-EXE.
        Assert.ThrowsExactly<InvalidDataException>(() => ManagedCoreVerifier.ValidateWindowsAmd64Executable(
            Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
        using System.Reflection.PortableExecutable.PEReader reader = new(new MemoryStream(bytes));
        int minimumFileSize = reader.PEHeaders.SectionHeaders.Max(section => section.PointerToRawData + section.SizeOfRawData);
        foreach (int length in new[] { 0, 63, 64, reader.PEHeaders.CoffHeaderStartOffset + 2,
            reader.PEHeaders.PEHeaderStartOffset, minimumFileSize / 2, minimumFileSize - 1 })
        {
            await File.WriteAllBytesAsync(sample, bytes.AsMemory(0, length));
            Assert.ThrowsExactly<InvalidDataException>(() => ManagedCoreVerifier.ValidateWindowsAmd64Executable(sample), $"length={length}");
        }
    }

    private static async Task<byte[]> CreateArchiveAsync(byte version = 0)
    {
        using MemoryStream zip = new();
        using (ZipArchive archive = new(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using Stream entry = await archive.CreateEntry("mihomo-windows-amd64.exe").OpenAsync();
            await using FileStream image = File.OpenRead(Environment.ProcessPath!);
            await image.CopyToAsync(entry);
            entry.WriteByte(version);
        }
        return zip.ToArray();
    }

    private static CoreUpdateManifest CreateManifest(byte[] archiveBytes, string version = "v0.0.0-test") =>
        new(
            version,
            new Uri($"https://github.com/MetaCubeX/mihomo/releases/download/{version}/mihomo-windows-amd64-{version}.zip"),
            Convert.ToHexString(SHA256.HashData(archiveBytes)));

    private sealed class CountingFailureHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
    private sealed class ArchiveHandler : HttpMessageHandler
    {
        private readonly byte[] _archiveBytes;

        public ArchiveHandler(byte[] archiveBytes) => _archiveBytes = archiveBytes;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_archiveBytes)
            });
    }

    private sealed class MutableArchiveHandler : HttpMessageHandler
    {
        public MutableArchiveHandler(byte[] archiveBytes)
        {
            ArchiveBytes = archiveBytes;
        }

        public byte[] ArchiveBytes { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ArchiveBytes)
            });
    }

    private sealed class OversizedArchiveHandler : HttpMessageHandler
    {
        public long DeclaredLength { get; set; }
        public bool BodyRead { get; set; }

        private sealed class ProbeStream(OversizedArchiveHandler owner) : MemoryStream([0])
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                owner.BodyRead = true;
                return base.ReadAsync(buffer, cancellationToken);
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            StreamContent content = new(new ProbeStream(this));
            content.Headers.ContentLength = DeclaredLength;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }
}
