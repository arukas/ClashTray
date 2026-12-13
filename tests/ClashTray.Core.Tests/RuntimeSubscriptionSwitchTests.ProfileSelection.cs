using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeSubscriptionSwitchTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LegacySelectionSurvivesRefreshAndDeletionCannotSelectADifferentProfileOnRestart(bool existingSettings)
    {
        for (int flags = 1; flags < 8; flags++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
            ConfigurationStore store = new(paths);
            List<ConfigurationProfile> profiles = [];
            foreach (string name in new[] { "A", "B", "C" })
            {
                ConfigurationProfile profile = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, name + ".yaml"), name);
                await RuntimeTestHelpers.WriteMetadataAsync(paths, profile with { IsActive = (flags & (1 << profiles.Count)) != 0 });
                profiles.Add(profile);
            }
            ConfigurationProfile expected = profiles.First(profile => (flags & (1 << profiles.IndexOf(profile))) != 0);
            if (existingSettings) { await File.WriteAllTextAsync(paths.SettingsFile, """{"schemaVersion":3,"activeConfigurationId":null,"futureFlag":17}"""); }
            await using (ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, candidateValidator: new AcceptingCandidateValidator()))
            {
                await runtime.InitializeAsync();
                Assert.AreEqual(expected.Id, runtime.Settings.ActiveConfigurationId, $"flags={flags}");
                Assert.AreEqual(expected.Name, runtime.Snapshot.Core.ConfigurationName);
                await runtime.ReloadConfigurationAsync(profiles.First(profile => profile.Id != expected.Id));
                Assert.AreEqual(expected.Id, runtime.Snapshot.Configurations.Single(profile => profile.IsActive).Id);
            }
            await using (ClashTrayRuntime restarted = RuntimeTestBuilder.Create(paths))
            {
                await restarted.InitializeAsync();
                Assert.AreEqual(expected.Id, restarted.Settings.ActiveConfigurationId);
                await restarted.DeleteConfigurationAsync(expected);
            }
            await using ClashTrayRuntime deleted = RuntimeTestBuilder.Create(paths);
            await deleted.InitializeAsync();
            Assert.IsNull(deleted.Settings.ActiveConfigurationId);
            Assert.IsFalse(deleted.Snapshot.Configurations.Any(profile => profile.IsActive));
            if (existingSettings)
            {
                using JsonDocument persisted = JsonDocument.Parse(await File.ReadAllTextAsync(paths.SettingsFile));
                Assert.AreEqual(17, persisted.RootElement.GetProperty("futureFlag").GetInt32());
            }
        }
    }

    [TestMethod]
    [DataRow("corrupt")]
    [DataRow("current")]
    [DataRow("future")]
    public async Task RecoveredAndExplicitlyEmptySettingsPreserveAnEmptySelectionAcrossRestarts(string state)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        ConfigurationProfile old = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "old.yaml"), "old");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, old with { IsActive = true });
        await File.WriteAllTextAsync(paths.SettingsFile, state switch
        {
            "current" => """{"schemaVersion":4,"activeConfigurationId":null}""",
            "future" => """{"schemaVersion":99,"activeConfigurationId":null,"futureFlag":17}""",
            _ => "{"
        });
        for (int start = 0; start < 2; start++)
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();
            Assert.IsNull(runtime.Settings.ActiveConfigurationId, $"state={state} start={start}");
            Assert.IsFalse(runtime.Snapshot.Configurations.Any(profile => profile.IsActive));
        }
    }

    [TestMethod]
    public async Task DeletingASiblingPreservesEveryCasingOfTheSavedActiveId()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        ConfigurationStore store = new(paths);
        ConfigurationProfile active = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "A.yaml"), "A");
        string[] spellings = [active.Id, active.Id.ToUpperInvariant()];
        foreach (string spelling in spellings)
        {
            ConfigurationProfile sibling = await store.ImportLocalAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "B.yaml"), "B");
            await new SettingsStore(paths).SaveAsync(new AppSettings(ActiveConfigurationId: spelling));
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();
            await runtime.DeleteConfigurationAsync(sibling);
            Assert.AreEqual(active.Id, runtime.Snapshot.Configurations.Single(profile => profile.IsActive).Id);
            Assert.AreEqual(active.Name, runtime.Snapshot.Core.ConfigurationName);
        }
    }

    [TestMethod]
    public async Task RuntimeInitializationKeepsOnlyOneActiveConfiguration()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        await RuntimeTestHelpers.WriteMetadataAsync(paths, first with { IsActive = true });
        await RuntimeTestHelpers.WriteMetadataAsync(paths, second with { IsActive = true });

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            await runtime.InitializeAsync();

            Assert.AreEqual(1, runtime.Snapshot.Configurations.Count(configuration => configuration.IsActive));
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
        }, async () =>
        {
            await TestFixtureDirectory.DeleteAsync(root);
        });
    }

    [TestMethod]
    public async Task SelectingConfigurationWhileCoreIsStoppedCommitsWithoutStartingCore()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        Directory.CreateDirectory(paths.CoreRoot);
        File.Copy(Environment.ProcessPath!, paths.ManagedCoreExecutable);
        ManagedCoreMetadata metadata = new(
            "v0.0.0-test",
            new Uri("https://example.com/mihomo.zip"),
            new string('0', 64),
            new string('0', 64));
        await File.WriteAllTextAsync(paths.ManagedCoreMetadata, JsonSerializer.Serialize(metadata));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
                paths,
                null,
                null,
                settings,
                candidateValidator: new AcceptingCandidateValidator());
            await runtime.InitializeAsync();

            await runtime.SetActiveConfigurationAsync(second.Id);

            Assert.AreEqual(second.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(CoreState.Stopped, runtime.Snapshot.Core.State);
            Assert.AreEqual("second", runtime.Snapshot.Core.ConfigurationName);
            Assert.AreEqual(second.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(1, settings.SaveCount);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task SelectingUnknownConfigurationDoesNotPersistOrChangeActiveSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
            await runtime.InitializeAsync();

            await Assert.ThrowsExactlyAsync<FileNotFoundException>(() =>
                runtime.SetActiveConfigurationAsync("missing-configuration"));

            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(0, settings.SaveCount);
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task FailedCandidateValidationDoesNotPersistOrChangeActiveSelection()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile first = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "first.yaml"),
            "first");
        ConfigurationProfile second = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "second.yaml"),
            "second");
        TestSettingsStore settings = new TestSettingsStore(
            new AppSettings(ActiveConfigurationId: first.Id));

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
                paths,
                null,
                null,
                settings,
                candidateValidator: new RejectingCandidateValidator());
            await runtime.InitializeAsync();

            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                runtime.SetActiveConfigurationAsync(second.Id));

            Assert.AreEqual(first.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(first.Id, runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive).Id);
            Assert.AreEqual(0, settings.SaveCount);
            Assert.IsFalse(File.Exists(paths.ConfigurationSwitchJournalFile));
        }, async () =>
        {
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [DataRow(5)]
    [DataRow(6)]
    [DataRow(7)]
    public async Task ReimportingActiveConfigurationRefreshesSnapshotAfterNoOpSelection(int sequence)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
        ConfigurationStore store = new(paths);
        string source = await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "active.yaml");
        string copy = Path.Combine(fixture.Root, "副本.yml");
        File.Copy(source, copy);
        ConfigurationProfile initial = await store.ImportLocalAsync(source, "old name");
        TestSettingsStore settings = new(new AppSettings(ActiveConfigurationId: initial.Id));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: settings,
            candidateValidator: new AcceptingCandidateValidator());
        await runtime.InitializeAsync();
        int saves = settings.SaveCount;
        string? publishedName = null;
        runtime.AppSnapshotChanged += (_, snapshot) => publishedName = snapshot.LocalDevice.ActiveConfigurationName;
        string[] names = ["开发", "Work & Home", "开发"];
        for (int step = 0; step < names.Length; step++)
        {
            string path = step == 1 ? copy : source;
            if ((sequence & (1 << step)) == 0)
            {
                await runtime.ImportLocalConfigurationAsync(path, names[step]);
            }
            else
            {
                await store.ImportLocalAsync(path, names[step]);
                await runtime.SetActiveConfigurationAsync(initial.Id);
            }
            ConfigurationProfile disk = (await store.ListAsync()).Single();
            ConfigurationProfile visible = runtime.Snapshot.Configurations.Single();
            Assert.AreEqual(initial.Id, disk.Id);
            Assert.AreEqual(initial.Path, disk.Path);
            Assert.AreEqual(names[step], disk.Name);
            Assert.AreEqual(disk with { IsActive = true }, visible);
            Assert.AreEqual(disk.Name, runtime.Snapshot.Core.ConfigurationName);
            Assert.AreEqual(disk.Name, publishedName);
            Assert.AreEqual(initial.Id, runtime.Settings.ActiveConfigurationId);
            Assert.AreEqual(saves, settings.SaveCount);
        }
    }

    [TestMethod]
    public async Task DeleteConfigurationDoesNotHoldReadRefreshBehindSettingsSave()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingSettingsStore settings = new(new AppSettings());
        FakeSystemProxyController proxy = new(SystemProxyState.Off);
        BlockingInstallService service = new();
        using RuntimeControllerHandler handler = new();
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            settings,
            proxy,
            new AcceptingCandidateValidator());
        Task? delete = null;
        Task? refresh = null;

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            string source = Path.Combine(root, "source.yaml");
            await File.WriteAllTextAsync(source, "proxies: []\n");
            ConfigurationProfile profile = await runtime.ImportLocalConfigurationAsync(source);
            runtime.AttachControllerForTesting(api, usingServiceCore: true);
            profile = runtime.Snapshot.Configurations.Single(configuration => configuration.IsActive);

            settings.BlockNextSave();
            delete = runtime.DeleteConfigurationAsync(profile);
            await settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            refresh = runtime.RefreshDataAsync();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(delete is { IsCompleted: false });

            settings.ReleaseSave();
            await Task.WhenAll(delete, refresh);
        }, async () =>
        {
            settings.ReleaseSave();
            if (delete is not null)
            {
                await delete.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (refresh is not null)
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }

    [TestMethod]
    public async Task ReloadConfigurationDoesNotHoldReadRefreshDuringValidation()
    {
        string root = TestFixtureDirectory.Create();
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        ConfigurationStore store = new ConfigurationStore(paths);
        ConfigurationProfile imported = await store.ImportLocalAsync(
            await RuntimeTestHelpers.WriteConfigAsync(root, "reload.yaml"),
            "reload");
        BlockingCandidateValidator validator = new();
        TestSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            settings,
            null,
            validator);
        Task? reload = null;
        Task? refresh = null;

        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            await runtime.InitializeAsync();
            ConfigurationProfile profile = runtime.Snapshot.Configurations
                .Single(configuration => configuration.Id == imported.Id);
            validator.BlockNextValidation();
            reload = runtime.ReloadConfigurationAsync(profile);
            await validator.ValidationEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            refresh = runtime.RefreshDataAsync();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(reload is { IsCompleted: false });

            validator.ReleaseValidation();
            await Task.WhenAll(reload, refresh);
        }, async () =>
        {
            validator.ReleaseValidation();
            if (reload is not null)
            {
                await reload.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (refresh is not null)
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }

            await runtime.DisposeAsync();
            if (Directory.Exists(root))
            {
                await TestFixtureDirectory.DeleteAsync(root);
            }
        });
    }
}
