using ClashTray.Contracts;
using ClashTray.Testing;
using System.Text;
using System.Text.Json;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class ConfigurationStoreTests
{
    private static readonly int[] ExpectedNewestItems = [2, 3];

    [TestMethod]
    public async Task LocalConfigurationLargerThanSixteenMiBIsRejectedWithoutCreatingProfile()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        try
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new(paths);
            string sourcePath = Path.Combine(root, "oversized.yaml");
            Directory.CreateDirectory(root);
            await using (FileStream stream = new(
                sourcePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous))
            {
                byte[] prefix = "mixed-port: 7890\n"u8.ToArray();
                await stream.WriteAsync(prefix);
                stream.SetLength(16L * 1024 * 1024 + 1);
            }

            InvalidDataException exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => store.ImportLocalAsync(sourcePath));

            StringAssert.Contains(exception.Message, "16 MiB", StringComparison.Ordinal);
            Assert.AreEqual(0, (await store.ListAsync()).Count);
            Assert.AreEqual(16L * 1024 * 1024 + 1, new FileInfo(sourcePath).Length);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
    [TestMethod]
    public async Task SubscriptionMetadataStoresUrlAsCurrentUserProtectedData()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler();
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            Uri uri = new Uri("https://subscription.invalid/config?token=secret-value");

            ConfigurationImportResult imported = await store.ImportSubscriptionWithResultAsync(uri);
            string metadata = await File.ReadAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, $"{imported.Profile.Id}.json"));

            Assert.IsFalse(metadata.Contains(uri.AbsoluteUri, StringComparison.Ordinal));
            Assert.IsFalse(metadata.Contains("secret-value", StringComparison.Ordinal));
            StringAssert.Contains(metadata, "subscriptionUriProtected", StringComparison.Ordinal);
            Assert.AreEqual(uri, (await store.ListAsync()).Single().SubscriptionUri);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task LegacyPlaintextSubscriptionMetadataMigratesToProtectedData()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        string id = "0123456789abcdef";
        Uri uri = new Uri("https://subscription.invalid/config?token=legacy-secret");
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths);
            string configurationPath = Path.Combine(paths.ConfigurationsRoot, $"{id}.yaml");
            await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
            await File.WriteAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, $"{id}.json"),
                JsonSerializer.Serialize(new
                {
                    id,
                    name = "Legacy",
                    path = configurationPath,
                    subscriptionUri = uri.AbsoluteUri,
                    isActive = false
                }));

            IReadOnlyList<ConfigurationProfile> profiles = await store.ListAsync();
            string migrated = await File.ReadAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, $"{id}.json"));

            Assert.AreEqual(uri, profiles.Single().SubscriptionUri);
            Assert.IsFalse(migrated.Contains(uri.AbsoluteUri, StringComparison.Ordinal));
            using JsonDocument document = JsonDocument.Parse(migrated);
            Assert.IsFalse(document.RootElement.TryGetProperty("subscriptionUri", out _));
            Assert.IsTrue(document.RootElement.TryGetProperty("subscriptionUriProtected", out _));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task SubscriptionImportAndRefreshSendBundledMihomoUserAgent(int downloads)
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler();
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            Uri uri = new Uri("https://subscription.invalid/config");
            for (int index = 0; index < downloads; index++)
            {
                // Manual and scheduled refresh use the same import path with the saved URI/name.
                ConfigurationImportResult update = await store.ImportSubscriptionWithResultAsync(uri, "Test subscription");
                Assert.AreEqual(index == 0, update.ContentChanged);
                Assert.AreEqual(uri, update.Profile.SubscriptionUri);
                Assert.AreEqual(64, update.Sha256.Length);
                Assert.AreEqual("mixed-port: 7890\n", await File.ReadAllTextAsync(update.Profile.Path));
            }

            Assert.AreEqual("v1.19.34", BundledMihomo.Version);
            Assert.AreEqual(downloads, handler.UserAgents.Count);
            Assert.IsTrue(handler.UserAgents.All(ua => ua == BundledMihomo.UserAgent));
            Assert.AreEqual(1, (await store.ListAsync()).Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SubscriptionImportDetectsChangedContentBySha256()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler();
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            Uri uri = new Uri("https://subscription.invalid/config");

            ConfigurationImportResult first = await store.ImportSubscriptionWithResultAsync(uri);
            handler.ResponseBody = "mixed-port: 7891\n";
            ConfigurationImportResult second = await store.ImportSubscriptionWithResultAsync(uri);

            Assert.IsTrue(first.ContentChanged);
            Assert.IsTrue(second.ContentChanged);
            Assert.AreNotEqual(first.Sha256, second.Sha256);
            Assert.AreEqual("mixed-port: 7891\n", await File.ReadAllTextAsync(second.Profile.Path));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SubscriptionUserAgentDoesNotBypassConfigurationValidation()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler { ResponseBody = "<html>Login required</html>" };
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/config")));
            Assert.AreEqual(BundledMihomo.UserAgent, handler.UserAgents.Single());
            Assert.AreEqual(0, (await store.ListAsync()).Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task RejectedSubscriptionCandidatePreservesLastAcceptedConfiguration()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler();
        CandidateValidator validator = new CandidateValidator();
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler, validator);
            Uri uri = new Uri("https://subscription.invalid/config");

            ConfigurationImportResult first = await store.ImportSubscriptionWithResultAsync(uri);
            string previousContent = await File.ReadAllTextAsync(first.Profile.Path);
            string previousMetadata = await File.ReadAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, $"{first.Profile.Id}.json"));

            validator.Reject = true;
            handler.ResponseBody = "mixed-port: not-a-number\n";

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.ImportSubscriptionWithResultAsync(uri));

            Assert.AreEqual(previousContent, await File.ReadAllTextAsync(first.Profile.Path));
            Assert.AreEqual(
                previousMetadata,
                await File.ReadAllTextAsync(Path.Combine(paths.ConfigurationsRoot, $"{first.Profile.Id}.json")));
            ConfigurationProfile current = (await store.ListAsync()).Single();
            Assert.AreEqual(first.Profile.LastRefreshed, current.LastRefreshed);
            Assert.AreEqual(
                0,
                Directory.EnumerateFiles(paths.ConfigurationsRoot, ".candidate-*").Count());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task SubscriptionRefreshBackupRestoresContentAndMetadata()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        using SubscriptionHandler handler = new SubscriptionHandler();
        try
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            Uri uri = new Uri("https://subscription.invalid/config");

            ConfigurationImportResult first = await store.ImportSubscriptionWithResultAsync(uri, "Test subscription");
            string previousContent = await File.ReadAllTextAsync(first.Profile.Path);
            string metadataPath = Path.Combine(paths.ConfigurationsRoot, $"{first.Profile.Id}.json");
            string previousMetadata = await File.ReadAllTextAsync(metadataPath);
            ConfigurationProfileBackup backup = await store.CaptureBackupAsync(first.Profile);
            Guid backupId = Guid.NewGuid();
            await store.SavePersistentBackupAsync(backupId, first.Profile, backup);

            handler.ResponseBody = "mixed-port: 7891\n";
            ConfigurationImportResult refreshed = await store.ImportSubscriptionWithResultAsync(uri, "Test subscription");
            Assert.AreNotEqual(previousContent, await File.ReadAllTextAsync(refreshed.Profile.Path));

            Assert.IsTrue(await store.RestorePersistentBackupAsync(backupId, first.Profile.Id));

            Assert.AreEqual(previousContent, await File.ReadAllTextAsync(first.Profile.Path));
            Assert.AreEqual(previousMetadata, await File.ReadAllTextAsync(metadataPath));
            await store.ClearPersistentBackupAsync(backupId);
            Assert.IsFalse(Directory.EnumerateFiles(paths.ConfigurationSwitchBackupsRoot).Any());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class SubscriptionHandler : HttpMessageHandler
    {
        public List<string> UserAgents { get; } = [];
        public string ResponseBody { get; set; } = "mixed-port: 7890\n";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string userAgent = request.Headers.UserAgent.ToString();
            UserAgents.Add(userAgent);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(userAgent == BundledMihomo.UserAgent ? ResponseBody : "unsupported client"),
            });
        }
    }

    [TestMethod]
    public async Task SubscriptionWithOnlyRulesImportsAndAnErrorResponsePreservesTheProfile()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            const string ruleProfile = "\uFEFF---\n'rules':\n- MATCH,DIRECT\n";
            using SubscriptionHandler handler = new() { ResponseBody = ruleProfile };
            ConfigurationStore store = new(paths, handler);
            Uri uri = new("https://subscription.invalid/rules");
            ConfigurationProfile imported = await store.ImportSubscriptionAsync(uri);
            byte[] saved = await File.ReadAllBytesAsync(imported.Path);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(ruleProfile), saved);

            handler.ResponseBody = "error: 'mixed-port: unavailable'\n# proxies: []\n";
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ImportSubscriptionAsync(uri));
            CollectionAssert.AreEqual(saved, await File.ReadAllBytesAsync(imported.Path));
            Assert.AreEqual(imported.LastRefreshed, (await store.ListAsync()).Single().LastRefreshed);
        });
    }

    private sealed class CandidateValidator : IConfigurationCandidateValidator
    {
        public bool Reject { get; set; }

        public Task ValidateAsync(string candidatePath, CancellationToken cancellationToken = default)
        {
            if (Reject)
            {
                throw new InvalidDataException("candidate rejected");
            }

            return Task.CompletedTask;
        }
    }

    [TestMethod]
    public void ValidateYamlAcceptsMihomoConfiguration()
    {
        ConfigurationStore.ValidateYaml("mixed-port: 7890\nmode: rule\n"u8);
    }

    [TestMethod]
    public async Task UnchangedSubscriptionRestoresDownloadedBytesIfFileChangesBeforeCommit()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            using SubscriptionHandler handler = new();
            ConfigurationStore store = new(paths, handler);
            Uri uri = new("https://subscription.invalid/rules");
            ConfigurationProfile profile = await store.ImportSubscriptionAsync(uri);
            SubscriptionDownload pending = await store.DownloadSubscriptionAsync(uri, profile.Name);
            Assert.IsFalse(pending.ContentChanged);
            await File.WriteAllTextAsync(profile.Path, "rules: []\n");

            ConfigurationImportResult result = await store.CommitSubscriptionDownloadAsync(pending, profile);

            Assert.IsTrue(result.ContentChanged);
            Assert.AreEqual(handler.ResponseBody, await File.ReadAllTextAsync(profile.Path));
        });
    }

    [TestMethod]
    [DataRow("https://example.invalid/profile")]
    [DataRow("# mixed-port: 7890\n")]
    [DataRow("error:\n  rules: []\n")]
    [DataRow("rules: []\n- MATCH,DIRECT\n")]
    public void ImportRejectsTextWithoutAMihomoRootOrWithAnInvalidSequence(string text)
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ConfigurationStore.ValidateYaml(Encoding.UTF8.GetBytes(text)));
    }

    [TestMethod]
    public void ValidateYamlRejectsEmptyContent()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ConfigurationStore.ValidateYaml(ReadOnlySpan<byte>.Empty));
    }

    [TestMethod]
    public void ValidateYamlRejectsInvalidUtf8()
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            ConfigurationStore.ValidateYaml(new byte[]
            {
                (byte)'m', (byte)'i', (byte)'x', (byte)'e', (byte)'d',
                (byte)'-', (byte)'p', (byte)'o', (byte)'r', (byte)'t', (byte)':', 0xFF
            }));
    }

    [TestMethod]
    public void BoundedBufferRetainsNewestItems()
    {
        BoundedBuffer<int> buffer = new BoundedBuffer<int>(2);
        buffer.Add(1);
        buffer.Add(2);
        buffer.Add(3);

        CollectionAssert.AreEqual(ExpectedNewestItems, buffer.Snapshot().ToArray());
    }

    [TestMethod]
    public async Task ReloadRejectsConfigurationPathOutsideStore()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        string outsidePath = Path.Combine(root, "outside.yaml");
        await File.WriteAllTextAsync(outsidePath, "mixed-port: 7890\n");

        try
        {
            ConfigurationProfile profile = new ConfigurationProfile("outside", "outside", outsidePath, null, null, false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ReloadAsync(profile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ListIgnoresMetadataWithPathTraversalIdentifier()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        string configurationPath = Path.Combine(paths.ConfigurationsRoot, "valid.yaml");
        await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
        await File.WriteAllTextAsync(
            Path.Combine(paths.ConfigurationsRoot, "malicious.json"),
            "{\"Id\":\"..\\\\outside\\\\target\",\"Name\":\"bad\",\"Path\":\""
            + configurationPath.Replace("\\", "\\\\", StringComparison.Ordinal)
            + "\",\"IsActive\":false}");

        try
        {
            IReadOnlyList<ConfigurationProfile> profiles = await store.ListAsync();

            Assert.AreEqual(0, profiles.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task DeleteRejectsMetadataPathTraversalIdentifier()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        string configurationPath = Path.Combine(paths.ConfigurationsRoot, "valid.yaml");
        await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
        string outsidePath = Path.Combine(root, "outside.json");
        await File.WriteAllTextAsync(outsidePath, "keep");

        try
        {
            ConfigurationProfile profile = new ConfigurationProfile(
                "..\\outside",
                "bad",
                configurationPath,
                null,
                null,
                false);

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.DeleteAsync(profile));
            Assert.AreEqual("mixed-port: 7890\n", await File.ReadAllTextAsync(configurationPath));
            Assert.AreEqual("keep", await File.ReadAllTextAsync(outsidePath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
