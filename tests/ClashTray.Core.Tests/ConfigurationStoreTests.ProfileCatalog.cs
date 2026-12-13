using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class ConfigurationStoreTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MigrationOfAnOlderReadCannotResurrectOrReplaceTheCurrentProfile(bool delete)
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            ConfigurationStore store = new(paths);
            const string id = "0123456789abcdef";
            string path = Path.Combine(paths.ConfigurationsRoot, id + ".yaml");
            string metadata = Path.ChangeExtension(path, ".json");
            Uri subscription = new("https://example.invalid/profile");
            ConfigurationProfile profile = new(id, "legacy", path, subscription, null, false);
            byte[] original = JsonSerializer.SerializeToUtf8Bytes(new { id, name = profile.Name, path, subscriptionUri = subscription });
            await File.WriteAllTextAsync(path, "rules: []");
            await File.WriteAllBytesAsync(metadata, original);
            if (delete) { await store.DeleteAsync(profile); }
            else { await File.WriteAllTextAsync(metadata, JsonSerializer.Serialize(new { id, name = "current", path })); }

            ConfigurationProfile? migrated = await store.ReadAndMigrateLegacyMetadataAsync(id, CancellationToken.None);
            Assert.AreEqual(delete ? null : "current", migrated?.Name);
            IReadOnlyList<ConfigurationProfile> after = await store.ListAsync();
            if (delete) { Assert.IsFalse(File.Exists(metadata)); Assert.IsEmpty(after); }
            else { Assert.AreEqual("current", after.Single().Name); }
        });
    }

    [TestMethod]
    public async Task CancelledEnumerationStopsEvenWhenNoMetadataCanBeLoaded()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            ConfigurationStore store = new(paths);
            CancellationToken cancelled = new(canceled: true);
            for (int ignoredFiles = 0; ignoredFiles < 3; ignoredFiles++)
            {
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => store.ListAsync(cancelled));
                await File.WriteAllTextAsync(Path.Combine(paths.ConfigurationsRoot, $"backup-{ignoredFiles}.json"), "{}");
            }
        });
    }

    [TestMethod]
    public async Task CopiedOrMismatchedProfileMetadataCannotReplaceAnotherProfile()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            ConfigurationStore store = new(paths);
            string[] ids = ["0123456789abcdef", "fedcba9876543210"];
            foreach (string id in ids)
            {
                string yaml = Path.Combine(paths.ConfigurationsRoot, id + ".yaml");
                await File.WriteAllTextAsync(yaml, "rules: []");
                await File.WriteAllTextAsync(Path.ChangeExtension(yaml, ".json"),
                    JsonSerializer.Serialize(new { id, name = id, path = yaml }));
            }
            ConfigurationProfile[] originals = (await store.ListAsync()).ToArray();
            Assert.AreEqual(2, originals.Length);
            foreach (ConfigurationProfile profile in originals)
            {
                ConfigurationProfile other = originals.Single(item => item.Id != profile.Id);
                File.Copy(Path.ChangeExtension(profile.Path, ".json"), Path.Combine(paths.ConfigurationsRoot, "backup.json"), true);
                Assert.AreEqual(2, (await store.ListAsync()).Count);
                await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.DeleteAsync(profile with { Path = other.Path }));
                Assert.AreEqual("rules: []", await File.ReadAllTextAsync(other.Path));
                Assert.AreEqual(2, (await store.ListAsync()).Count);
            }
        });
    }

    [TestMethod]
    public async Task LocalConfigurationLargerThanSixteenMiBIsRejectedWithoutCreatingProfile()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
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
        });
    }

    [TestMethod]
    [DataRow(".yml", true, false)]
    [DataRow(".yaml", true, false)]
    [DataRow(".yml", false, false)]
    [DataRow(".yaml", false, false)]
    [DataRow(".yml", true, true)]
    [DataRow(".yaml", true, true)]
    public async Task InterruptedDeleteReconcilesOnlyItsStagedMetadata(string extension, bool yamlSurvived, bool replaced)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        string source = Path.Combine(fixture.Root, "example" + extension);
        await File.WriteAllTextAsync(source, "rules: []\n");
        ConfigurationProfile profile = await store.ImportLocalAsync(source);
        string metadata = Path.Combine(paths.ConfigurationsRoot, profile.Id + ".json");
        string marker = profile.Path + ".delete-pending";
        byte[] previous = await File.ReadAllBytesAsync(metadata);
        File.Move(metadata, marker);
        if (!yamlSurvived) { File.Delete(profile.Path); }
        if (replaced) { await RuntimeTestHelpers.WriteMetadataAsync(paths, profile with { Name = "replacement" }); }
        string unrelated = Path.Combine(paths.ConfigurationsRoot, "notes.yaml.delete-pending");
        await File.WriteAllTextAsync(unrelated, "keep");
        string mismatched = Path.Combine(paths.ConfigurationsRoot, "0123456789abcdef.yml.delete-pending");
        await File.WriteAllBytesAsync(mismatched, previous);

        for (int replay = 0; replay < 2; replay++)
        {
            IReadOnlyList<ConfigurationProfile> profiles = await new ConfigurationStore(paths).ListAsync();
            Assert.AreEqual(yamlSurvived ? 1 : 0, profiles.Count);
            if (yamlSurvived)
            {
                Assert.AreEqual(replaced ? "replacement" : profile.Name, profiles.Single().Name);
                if (!replaced) { CollectionAssert.AreEqual(previous, await File.ReadAllBytesAsync(metadata)); }
            }
            Assert.IsFalse(File.Exists(marker));
            Assert.AreEqual("keep", await File.ReadAllTextAsync(unrelated));
            CollectionAssert.AreEqual(previous, await File.ReadAllBytesAsync(mismatched));
        }
    }

    [TestMethod]
    public async Task LockedDeleteMarkerCannotDelayOrChangeAnotherProfilesRecovery()
    {
        for (int mask = 0; mask < 8; mask++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
            ConfigurationStore store = new(paths);
            List<ConfigurationProfile> profiles = [];
            for (int i = 0; i < 2; i++)
            {
                string source = Path.Combine(fixture.Root, i == 0 ? "first.yml" : "second.yaml");
                await File.WriteAllTextAsync(source, $"mixed-port: {8100 + i}\n");
                profiles.Add(await store.ImportLocalAsync(source));
            }
            string[] metadata = profiles.Select(p => Path.Combine(paths.ConfigurationsRoot, p.Id + ".json")).ToArray();
            string[] markers = profiles.Select(p => p.Path + ".delete-pending").ToArray();
            byte[][] original = [await File.ReadAllBytesAsync(metadata[0]), await File.ReadAllBytesAsync(metadata[1])];
            for (int i = 0; i < 2; i++)
            {
                File.Move(metadata[i], markers[i]);
                if ((mask & (1 << i)) == 0) { File.Delete(profiles[i].Path); }
            }
            int locked = mask >> 2;
            await using (FileStream held = File.Open(markers[locked], FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await VerifyCatalogAsync(locked);
            }
            await VerifyCatalogAsync(-1);

            async Task VerifyCatalogAsync(int blocked)
            {
                IReadOnlyList<ConfigurationProfile> catalog = await new ConfigurationStore(paths).ListAsync();
                for (int i = 0; i < 2; i++)
                {
                    bool survives = (mask & (1 << i)) != 0;
                    bool visible = survives && i != blocked;
                    Assert.AreEqual(i == blocked, File.Exists(markers[i]));
                    Assert.AreEqual(survives, File.Exists(profiles[i].Path));
                    Assert.AreEqual(visible, catalog.Any(item => item.Id == profiles[i].Id));
                    Assert.AreEqual(visible, File.Exists(metadata[i]));
                    if (visible) { CollectionAssert.AreEqual(original[i], await File.ReadAllBytesAsync(metadata[i])); }
                }
            }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task FailedDeletePreservesBothConfigurationFilesForRetry(bool lockMetadata)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        string source = Path.Combine(fixture.Root, "test.yaml");
        await File.WriteAllTextAsync(source, "rules: []\n");
        ConfigurationProfile profile = await store.ImportLocalAsync(source);
        string metadata = Path.Combine(paths.ConfigurationsRoot, profile.Id + ".json");
        byte[] yaml = await File.ReadAllBytesAsync(profile.Path);
        byte[] json = await File.ReadAllBytesAsync(metadata);

        await using (FileStream held = File.OpenRead(lockMetadata ? metadata : profile.Path))
        {
            Exception? failure = null;
            try { await store.DeleteAsync(profile); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failure = error; }
            Assert.IsNotNull(failure);
            CollectionAssert.AreEqual(yaml, await File.ReadAllBytesAsync(profile.Path));
            CollectionAssert.AreEqual(json, await File.ReadAllBytesAsync(metadata));
        }
        await store.DeleteAsync(profile);
        Assert.IsFalse(File.Exists(profile.Path));
        Assert.IsFalse(File.Exists(metadata));
        Assert.IsFalse(File.Exists(profile.Path + ".delete-pending"));
    }

    [TestMethod]
    [DataRow(".yml", ".yaml")]
    [DataRow(".yaml", ".yml")]
    [DataRow(".YML", ".yaml")]
    public async Task IdenticalLocalContentKeepsOneManagedPathAcrossExtensions(string firstExtension, string secondExtension)
    {
        for (int trial = 0; trial < 12; trial++)
        {
            await VerifyLocalReimportAsync(firstExtension, secondExtension);
        }
    }

    private static async Task VerifyLocalReimportAsync(string firstExtension, string secondExtension)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        string first = Path.Combine(fixture.Root, "first" + firstExtension);
        string second = Path.Combine(fixture.Root, "second" + secondExtension);
        await File.WriteAllTextAsync(first, "rules: ['MATCH,DIRECT']\n");
        File.Copy(first, second);

        ConfigurationProfile original = await store.ImportLocalAsync(first);
        Assert.IsTrue(string.Equals(firstExtension, Path.GetExtension(original.Path), StringComparison.OrdinalIgnoreCase));
        ConfigurationProfile updated = await store.ImportLocalAsync(second);
        Assert.AreEqual(original.Id, updated.Id);
        Assert.AreEqual(original.Path, updated.Path);
        Assert.AreEqual(updated, await store.FindAsync(original.Id));
        Assert.AreEqual(1, Directory.GetFiles(paths.ConfigurationsRoot, "*.y*ml").Length);
        await store.DeleteAsync(updated);
        Assert.IsEmpty(Directory.GetFiles(paths.ConfigurationsRoot, "*.y*ml"));
        Assert.IsEmpty(Directory.GetFiles(paths.ConfigurationsRoot, "*.json"));
        Assert.IsFalse(File.Exists(updated.Path + ".delete-pending"));
        Assert.IsTrue(File.Exists(first) && File.Exists(second));

        ConfigurationProfile[] simultaneous = await Task.WhenAll(store.ImportLocalAsync(first), new ConfigurationStore(paths).ImportLocalAsync(second));
        Assert.AreEqual(simultaneous[0].Path, simultaneous[1].Path);
        Assert.AreEqual(1, Directory.GetFiles(paths.ConfigurationsRoot, "*.y*ml").Length);
    }

    [TestMethod]
    [DataRow("local")]
    [DataRow("legacy")]
    [DataRow("protected")]
    [DataRow("missing")]
    [DataRow("malformed")]
    [DataRow("mismatched")]
    [DataRow("locked")]
    public async Task PointLookupAgreesWithTheCatalogWithoutMigratingUnrelatedProfiles(string kind)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        ConfigurationStore store = new(paths);
        const string id = "abcdef0123456789";
        const string neighbor = "1234567890abcdef";
        string targetPath = Path.Combine(paths.ConfigurationsRoot, id + ".json");
        string neighborPath = Path.Combine(paths.ConfigurationsRoot, neighbor + ".json");
        ConfigurationProfile other = new(neighbor, "neighbor", Path.Combine(paths.ConfigurationsRoot, neighbor + ".yml"),
            new Uri("https://subscription.invalid/neighbor"), null, false);
        await RuntimeTestHelpers.WriteMetadataAsync(paths, other);
        byte[] previous = await File.ReadAllBytesAsync(neighborPath);
        ConfigurationProfile target = new(id, "target", Path.Combine(paths.ConfigurationsRoot, id + ".yaml"),
            kind == "local" ? null : new Uri("https://subscription.invalid/target"), null, false);
        if (kind != "missing") { await RuntimeTestHelpers.WriteMetadataAsync(paths, target); }
        if (kind == "malformed") { await File.WriteAllTextAsync(targetPath, "{"); }
        if (kind == "mismatched") { await File.WriteAllBytesAsync(targetPath, previous); }
        if (kind == "protected") { await store.ReadAndMigrateLegacyMetadataAsync(id, CancellationToken.None); }
        await using FileStream? held = kind == "locked"
            ? new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.Delete) : null;

        ConfigurationProfile? found = await store.FindAsync(id.ToUpperInvariant());
        CollectionAssert.AreEqual(previous, await File.ReadAllBytesAsync(neighborPath));
        Assert.AreEqual(kind is "local" or "legacy" or "protected" ? target : null, found);
        Assert.AreEqual(found, (await store.ListAsync()).FirstOrDefault(profile => profile.Id == id));
    }

    [TestMethod]
    public async Task ReloadRejectsConfigurationPathOutsideStore()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths);
            string outsidePath = Path.Combine(root, "outside.yaml");
            await File.WriteAllTextAsync(outsidePath, "mixed-port: 7890\n");
            ConfigurationProfile profile = new ConfigurationProfile("outside", "outside", outsidePath, null, null, false);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.ReloadAsync(profile));
        });
    }

    [TestMethod]
    public async Task ListIgnoresMetadataWithPathTraversalIdentifier()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths);
            string configurationPath = Path.Combine(paths.ConfigurationsRoot, "valid.yaml");
            await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
            await File.WriteAllTextAsync(
                Path.Combine(paths.ConfigurationsRoot, "malicious.json"),
                "{\"Id\":\"..\\\\outside\\\\target\",\"Name\":\"bad\",\"Path\":\""
                + configurationPath.Replace("\\", "\\\\", StringComparison.Ordinal)
                + "\",\"IsActive\":false}");
            IReadOnlyList<ConfigurationProfile> profiles = await store.ListAsync();

            Assert.AreEqual(0, profiles.Count);
        });
    }

    [TestMethod]
    public async Task DeleteRejectsMetadataPathTraversalIdentifier()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            ConfigurationStore store = new ConfigurationStore(paths);
            string configurationPath = Path.Combine(paths.ConfigurationsRoot, "valid.yaml");
            await File.WriteAllTextAsync(configurationPath, "mixed-port: 7890\n");
            string outsidePath = Path.Combine(root, "outside.json");
            await File.WriteAllTextAsync(outsidePath, "keep");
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
        });
    }
}
