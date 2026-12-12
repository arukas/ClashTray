using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SettingsStoreTests
{
    private static readonly string[] LanguageKeys = ["language", "LANGUAGE", "Language", "LaNgUaGe"];
    private static readonly string[] Languages = ["en-US", "zh-CN", "system", " ZH-cn "];
    private static readonly bool[] RemoveFile = [true, false];

    [TestMethod]
    public async Task ErrorReportingRequiresOptInAndCanBeTurnedOffAgain()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        SettingsStore store = new(paths);
        await File.WriteAllTextAsync(paths.SettingsFile, "{\"schemaVersion\":4}");
        AppSettings original = await store.LoadAsync();
        Assert.IsFalse(original.ErrorReportingEnabled);
        AppSettingsPatch optIn = AppSettingsPatch.Diff(original, original with { ErrorReportingEnabled = true });
        Assert.IsFalse(optIn.IsEmpty);
        await store.SaveAsync(optIn.Apply(original));
        AppSettings enabled = await store.LoadAsync();
        Assert.IsTrue(enabled.ErrorReportingEnabled);
        await store.SaveAsync(AppSettingsPatch.Diff(enabled, original).Apply(enabled));
        Assert.IsFalse((await store.LoadAsync()).ErrorReportingEnabled);
    }

    [TestMethod]
    public async Task EarlyLanguageAndFullSettingsUseTheSameCaseAndLastValueRules()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            SettingsStore store = new(paths);
            foreach (string spelling in LanguageKeys)
            {
                foreach (string language in Languages)
                {
                    string json = $"{{\"language\":\"en-US\",\"{spelling}\":\"{language}\"}}";
                    await File.WriteAllTextAsync(paths.SettingsFile, json);
                    Assert.AreEqual(language, (await store.LoadAsync()).Language);
                    Assert.AreEqual(language switch { "system" => null, " ZH-cn " => "zh-CN", _ => language }, SettingsStore.ReadLanguageOverride(paths), json);
                }
            }
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }

    [TestMethod]
    public async Task RecreatingSettingsAfterLossCannotResurrectOlderExtensionFields()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            SettingsStore store = new(paths);
            foreach (bool remove in RemoveFile)
            {
                await File.WriteAllTextAsync(paths.SettingsFile, "{\"removedPreference\":42}");
                Assert.AreEqual(SettingsLoadStatus.Loaded, (await store.LoadWithStatusAsync()).Status);
                if (remove) { File.Delete(paths.SettingsFile); }
                else { await File.WriteAllTextAsync(paths.SettingsFile, "null"); }
                SettingsLoadResult afterLoss = await store.LoadWithStatusAsync();
                Assert.AreEqual(remove ? SettingsLoadStatus.FirstRun : SettingsLoadStatus.Recovered, afterLoss.Status);
                await store.SaveAsync(afterLoss.Settings);
                using JsonDocument saved = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.SettingsFile));
                Assert.IsFalse(saved.RootElement.TryGetProperty("removedPreference", out _));
            }
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }

    [TestMethod]
    public async Task SavingUnknownFieldsEitherRoundTripsOrLeavesTheReadableOriginalIntact()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            SettingsStore store = new(paths);
            int[] counts = [1, 45_000, 131_060];
            foreach (int count in counts)
            {
                string original = "{\"future\":[" + string.Join(',', Enumerable.Repeat(0, count)) + "]}";
                await File.WriteAllTextAsync(paths.SettingsFile, original);
                SettingsLoadResult loaded = await store.LoadWithStatusAsync();
                Assert.AreEqual(SettingsLoadStatus.Loaded, loaded.Status);
                AppSettings edited = loaded.Settings with { Theme = "dark" };
                if (count == 131_060)
                {
                    await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.SaveAsync(edited));
                    Assert.AreEqual(original, await File.ReadAllTextAsync(paths.SettingsFile));
                }
                else
                {
                    await store.SaveAsync(edited);
                    Assert.AreEqual(edited, (await store.LoadWithStatusAsync()).Settings);
                    using JsonDocument document = JsonDocument.Parse(await File.ReadAllBytesAsync(paths.SettingsFile));
                    Assert.AreEqual(count, document.RootElement.GetProperty("future").GetArrayLength());
                }
            }
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }

    [TestMethod]
    public async Task AllNonObjectJsonRootsAllowStartupAndPreserveTheOriginalForRecovery()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "service"));
            SettingsStore store = new(paths);
            string[] roots = ["[]", "null", "true", "4", "\"English\""];
            foreach (string json in roots)
            {
                await File.WriteAllTextAsync(paths.SettingsFile, json);
                Assert.IsNull(SettingsStore.ReadLanguageOverride(paths), json);
                Assert.AreEqual(json, await File.ReadAllTextAsync(paths.SettingsFile));
                SettingsLoadResult result = await store.LoadWithStatusAsync();
                Assert.AreEqual(SettingsLoadStatus.Recovered, result.Status, json);
                Assert.AreEqual(new AppSettings(), result.Settings);
                Assert.IsTrue(Directory.GetFiles(paths.LocalRoot, "settings.json.corrupt-*")
                    .Any(file => File.ReadAllText(file) == json));
            }
        }, () => TestFixtureDirectory.DeleteAsync(root));
    }

    [TestMethod]
    public async Task LoadFallsBackToDefaultsForInvalidPersistedSettings()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.SettingsFile,
            "{\"httpPort\":0,\"logLevel\":\"trace\",\"theme\":\"neon\"}");

        try
        {
            AppSettings settings = await new SettingsStore(paths).LoadAsync();

            Assert.AreEqual(new AppSettings(), settings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CorruptSettingsAreMovedAsideWithRecoveryStatus()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.SettingsFile, "{\"httpPort\":0}");

        try
        {
            SettingsLoadResult result = await new SettingsStore(paths).LoadWithStatusAsync();

            Assert.AreEqual(SettingsLoadStatus.Recovered, result.Status);
            Assert.AreEqual(new AppSettings(), result.Settings);
            string[] backups = Directory.GetFiles(paths.LocalRoot, "settings.json.corrupt-*");
            Assert.AreEqual(1, backups.Length);
            Assert.IsFalse(File.Exists(paths.SettingsFile));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task SaveRejectsInvalidPersistedValues()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        SettingsStore store = new SettingsStore(paths);

        try
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.SaveAsync(
                new AppSettings(LogLevel: "trace")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OversizedSettingsFallBackToDefaults()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();

        try
        {
            await File.WriteAllBytesAsync(paths.SettingsFile, new byte[256 * 1024 + 1]);

            AppSettings settings = await new SettingsStore(paths).LoadAsync();

            Assert.AreEqual(new AppSettings(), settings);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ProgramPreferencesRoundTrip()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        SettingsStore store = new SettingsStore(paths);
        AppSettings expected = new AppSettings(
            AllowLan: true,
            Ipv6: false,
            SystemProxyEnabled: true,
            TunEnabled: true);

        try
        {
            await store.SaveAsync(expected);

            Assert.AreEqual(expected, await store.LoadAsync());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
