using System.Text;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed partial class ConfigurationStoreTests
{
    [TestMethod]
    public async Task SubscriptionMetadataStoresUrlAsCurrentUserProtectedData()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler();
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
        });
    }

    [TestMethod]
    public async Task LegacyPlaintextSubscriptionMetadataMigratesToProtectedData()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string id = "0123456789abcdef";
            Uri uri = new Uri("https://subscription.invalid/config?token=legacy-secret");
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
        });
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task SubscriptionImportAndRefreshSendBundledMihomoUserAgent(int downloads)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler();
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

            Assert.AreEqual($"clash.meta/{BundledMihomo.Version}", BundledMihomo.UserAgent);
            Assert.AreEqual(downloads, handler.UserAgents.Count);
            Assert.IsTrue(handler.UserAgents.All(ua => ua == BundledMihomo.UserAgent));
            Assert.AreEqual(1, (await store.ListAsync()).Count);
        });
    }

    [TestMethod]
    public async Task SubscriptionImportDetectsChangedContentBySha256()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler();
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
        });
    }

    [TestMethod]
    public async Task SubscriptionUserAgentDoesNotBypassConfigurationValidation()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler { ResponseBody = "<html>Login required</html>" };
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/config")));
            Assert.AreEqual(BundledMihomo.UserAgent, handler.UserAgents.Single());
            Assert.AreEqual(0, (await store.ListAsync()).Count);
        });
    }

    [TestMethod]
    [DataRow("mixed-port: not-a-number\n")]
    [DataRow("rules: []\n")]
    [DataRow("proxies: []\n")]
    public async Task RejectedSubscriptionCandidatePreservesLastAcceptedConfiguration(string rejected)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler();
            CandidateValidator validator = new CandidateValidator();
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths, handler, validator);
            Uri uri = new Uri("https://subscription.invalid/config");

            ConfigurationImportResult first = await store.ImportSubscriptionWithResultAsync(uri);
            string previousContent = await File.ReadAllTextAsync(first.Profile.Path);
            string previousMetadata = await File.ReadAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, $"{first.Profile.Id}.json"));

            validator.Reject = true;
            handler.ResponseBody = rejected;

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                store.ImportSubscriptionWithResultAsync(uri));

            Assert.AreEqual(previousContent, await File.ReadAllTextAsync(first.Profile.Path));
            Assert.AreEqual(
                previousMetadata,
                await File.ReadAllTextAsync(Path.Combine(paths.ConfigurationsRoot, $"{first.Profile.Id}.json")));
            ConfigurationProfile current = (await store.ListAsync()).Single();
            Assert.AreEqual(first.Profile.LastRefreshed, current.LastRefreshed);
            Assert.HasCount(2, validator.Paths);
            Assert.IsTrue(validator.Paths.TrueForAll(path => !File.Exists(path)));
        });
    }

    [TestMethod]
    public async Task SubscriptionTransactionsPreserveProtectedMetadataAndTheLastAcceptedPair()
    {
        for (int sequence = 0; sequence < 27; sequence++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
            using SubscriptionHandler handler = new();
            CandidateValidator validator = new();
            ConfigurationStore store = new(paths, handler, validator);
            string marker = $"fixture-secret-{sequence}";
            Uri address = new($"https://subscription.invalid/a%2Fb?token={marker}&name=%E4%B8%AD");
            ConfigurationProfile profile = (await store.ImportSubscriptionWithResultAsync(address, "Fixture")).Profile;
            string metadata = Path.Combine(paths.ConfigurationsRoot, profile.Id + ".json");
            ConfigurationProfile sibling = await store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/other"));
            string siblingMetadata = Path.Combine(paths.ConfigurationsRoot, sibling.Id + ".json");
            byte[] siblingJson = await File.ReadAllBytesAsync(siblingMetadata);
            byte[] siblingYaml = await File.ReadAllBytesAsync(sibling.Path);
            byte[] acceptedYaml = await File.ReadAllBytesAsync(profile.Path);
            byte[] acceptedMetadata = await File.ReadAllBytesAsync(metadata);
            for (int step = 0, remaining = sequence; step < 3; step++, remaining /= 3)
            {
                int outcome = remaining % 3;
                handler.ResponseBody = $"mixed-port: {8000 + step}\n";
                validator.Reject = outcome == 0;
                Guid backupId = Guid.NewGuid();
                if (outcome == 2)
                {
                    await store.SavePersistentBackupAsync(backupId, profile, await store.CaptureBackupAsync(profile));
                }
                if (validator.Reject)
                {
                    await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ImportSubscriptionWithResultAsync(address, "Fixture"));
                }
                else
                {
                    ConfigurationImportResult result = await store.ImportSubscriptionWithResultAsync(address, "Fixture");
                    Assert.AreEqual(profile.Id, result.Profile.Id);
                    Assert.AreEqual(handler.ResponseBody, await File.ReadAllTextAsync(profile.Path));
                    if (outcome == 2)
                    {
                        Assert.IsTrue(await new ConfigurationStore(paths).RestorePersistentBackupAsync(backupId, profile.Id));
                    }
                    else
                    {
                        acceptedYaml = await File.ReadAllBytesAsync(profile.Path);
                        acceptedMetadata = await File.ReadAllBytesAsync(metadata);
                    }
                }
                ConfigurationStore reopened = new(paths);
                IReadOnlyList<ConfigurationProfile> catalog = await reopened.ListAsync();
                Assert.HasCount(2, catalog);
                profile = catalog.Single(item => item.Id == profile.Id);
                CollectionAssert.AreEqual(siblingJson, await File.ReadAllBytesAsync(siblingMetadata));
                CollectionAssert.AreEqual(siblingYaml, await File.ReadAllBytesAsync(sibling.Path));
                Assert.HasCount(step + 3, validator.Paths);
                Assert.AreEqual(address.AbsoluteUri, profile.SubscriptionUri?.AbsoluteUri);
                CollectionAssert.AreEqual(acceptedYaml, await File.ReadAllBytesAsync(profile.Path));
                CollectionAssert.AreEqual(acceptedMetadata, await File.ReadAllBytesAsync(metadata));
                string json = await File.ReadAllTextAsync(metadata);
                Assert.IsFalse(json.Contains(marker, StringComparison.Ordinal));
                using JsonDocument document = JsonDocument.Parse(json);
                Assert.IsFalse(document.RootElement.TryGetProperty("subscriptionUri", out _));
                Assert.IsFalse(string.IsNullOrEmpty(document.RootElement.GetProperty("subscriptionUriProtected").GetString()));
                Assert.IsTrue(validator.Paths.TrueForAll(path => !File.Exists(path)));
            }
        }
    }

    [TestMethod]
    public async Task SubscriptionRefreshBackupRestoresContentAndMetadata()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            using SubscriptionHandler handler = new SubscriptionHandler();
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
            ConfigurationSwitchJournalStore journals = new(paths);
            ConfigurationSwitchJournal restored = ConfigurationSwitchJournal.Create(ConfigurationSwitchSource.SubscriptionRefresh,
                first.Profile.Id, first.Profile.Id, false, false, SystemProxyState.Off, false, TunState.Off, 0)
                .WithContentBackup(backupId).WithStage(ConfigurationSwitchStage.RolledBack);
            await journals.SaveAsync(restored);
            Assert.IsNull((await journals.LoadPendingAsync(CancellationToken.None)).Message);
            Assert.IsFalse(Directory.EnumerateFiles(paths.ConfigurationSwitchBackupsRoot).Any());
        });
    }

    [TestMethod]
    public async Task SubscriptionTlsFailureExplainsHandshakeWithoutTheAddress()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        using SubscriptionHandler handler = new() { FailTls = true };
        ConfigurationStore store = new(paths, handler);
        HttpRequestException failure = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/private-token")));
        Assert.AreEqual(HttpRequestError.SecureConnectionError, failure.HttpRequestError);
        StringAssert.Contains(failure.Message, "TLS", StringComparison.Ordinal);
        Assert.IsFalse(failure.Message.Contains("private-token", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task SubscriptionHandshakeMessageIsIndependentOfUrlAndSpecificToTls()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        string? handshake = null;
        foreach (HttpRequestError category in Enum.GetValues<HttpRequestError>())
        {
            using SubscriptionHandler handler = new() { Failure = category };
            ConfigurationStore store = new(paths, handler);
            foreach (string address in new[] { "https://alpha.invalid/hiddenA?token=secretA", "https://beta.invalid:8443/hiddenB%2Fkey?auth=secretB" })
            {
                HttpRequestException error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
                    () => store.ImportSubscriptionAsync(new Uri(address)));
                Assert.AreEqual(category, error.HttpRequestError);
                if (category != HttpRequestError.SecureConnectionError)
                {
                    Assert.IsFalse(error.Message.Contains("TLS 握手", StringComparison.Ordinal));
                    continue;
                }
                handshake ??= error.Message;
                Assert.AreEqual(handshake, error.Message);
                StringAssert.Contains(error.Message, "TLS 握手", StringComparison.Ordinal);
                StringAssert.Contains(error.Message, "证书", StringComparison.Ordinal);
                foreach (string marker in new[] { "invalid", "hidden", "secret", "8443", "inner-detail" })
                {
                    Assert.IsFalse(error.Message.Contains(marker, StringComparison.OrdinalIgnoreCase));
                }
            }
        }
        Assert.IsNotNull(handshake);
        Assert.AreEqual(0, (await new ConfigurationStore(paths).ListAsync()).Count);
    }

    private sealed class SubscriptionHandler : HttpMessageHandler
    {
        public HttpRequestError? Failure { get; init; }
        public bool FailTls { get; init; }
        public List<string> UserAgents { get; } = [];
        public string ResponseBody { get; set; } = "mixed-port: 7890\n";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is HttpRequestError category)
            {
                throw new HttpRequestException(category, request.RequestUri!.AbsoluteUri, new IOException("inner-detail"));
            }
            if (FailTls) { throw new HttpRequestException(HttpRequestError.SecureConnectionError, request.RequestUri!.AbsoluteUri); }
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

    [TestMethod]
    public async Task TemporarilyHeldRejectedCandidatePreservesValidationFailureAndCleansItsOwnFile()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            using SubscriptionHandler handler = new();
            CandidateValidator validator = new() { Reject = true, HoldRejectedCandidate = true };
            ConfigurationStore store = new(paths, handler, validator);
            try
            {
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                    store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/locked")));
                Assert.HasCount(1, validator.Paths);
                Assert.IsFalse(File.Exists(validator.Paths[0]));
                Assert.IsEmpty(await store.ListAsync());
            }
            finally { await validator.Release; }
        });
    }

    [TestMethod]
    public async Task PersistentCandidateLockReportsBothValidationAndCleanupFailures()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            using SubscriptionHandler handler = new();
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CandidateValidator validator = new() { Reject = true, HoldRejectedCandidate = true, ReleaseGate = release.Task };
            ConfigurationStore store = new(paths, handler, validator);
            try
            {
                IOException failure = await Assert.ThrowsExactlyAsync<IOException>(() =>
                    store.ImportSubscriptionAsync(new Uri("https://subscription.invalid/locked")));
                Assert.IsInstanceOfType<AggregateException>(failure.InnerException);
                AggregateException causes = (AggregateException)failure.InnerException;
                Assert.IsInstanceOfType<InvalidDataException>(causes.InnerExceptions[0]);
                Assert.IsInstanceOfType<IOException>(causes.InnerExceptions[1]);
                Assert.IsEmpty(await store.ListAsync());
            }
            finally { release.TrySetResult(); await validator.Release; }
        });
    }

    private sealed class CandidateValidator : IConfigurationCandidateValidator
    {
        public bool Reject { get; set; }
        public bool HoldRejectedCandidate { get; init; }
        public Task? ReleaseGate { get; init; }
        public List<string> Paths { get; } = [];
        public Task Release { get; private set; } = Task.CompletedTask;

        public Task ValidateAsync(string candidatePath, CancellationToken cancellationToken = default)
        {
            Paths.Add(candidatePath);
            if (Reject)
            {
                if (HoldRejectedCandidate) { Release = ReleaseLaterAsync(candidatePath, ReleaseGate); }
                throw new InvalidDataException("candidate rejected");
            }

            return Task.CompletedTask;
        }

        private static async Task ReleaseLaterAsync(string candidatePath, Task? gate)
        {
            using FileStream held = File.OpenRead(candidatePath);
            await (gate ?? Task.Delay(100));
        }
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
}
