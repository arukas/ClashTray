using System.Text.Json;
using ClashTray.Testing;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeSettingsTests
{
    [TestMethod]
    public async Task FailedRunningCoreSettingsRestartRestoresPreviousSettings()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        TestSettingsStore settings = new TestSettingsStore(new AppSettings());
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);

        AppSettings previous = runtime.Settings;
        runtime.AttachControllerForTesting(api, usingServiceCore: false);

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.UpdateSettingsAsync(new AppSettingsPatch(HttpPort: SettingPatchValue.Set(previous.HttpPort + 1))));

        Assert.AreEqual(previous, runtime.Settings);
        Assert.AreEqual(previous, settings.Settings);
        StringAssert.Contains(exception.Message, "设置应用失败", StringComparison.Ordinal);

        await runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));
        Assert.AreEqual("dark", runtime.Settings.Theme);
    }

    [TestMethod]
    public async Task QueuedSettingsUpdatesPreserveChangesToDifferentFields()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        TestSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
        OperationGate.Lease blocker = await runtime.AcquireSharedOperationForTestingAsync();

        try
        {
            AppSettings stale = runtime.Settings;
            AppSettingsPatch settingsPagePatch = AppSettingsPatch.Diff(stale, stale with { SubscriptionRefreshHours = 37 });
            Task refreshInterval = runtime.UpdateSettingsAsync(settingsPagePatch);
            Task theme = runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));

            blocker.Dispose();
            await Task.WhenAll(refreshInterval, theme);

            Assert.AreEqual(37, runtime.Settings.SubscriptionRefreshHours);
            Assert.AreEqual("dark", runtime.Settings.Theme);
            Assert.AreEqual(runtime.Settings, settings.Settings);
        }
        finally
        {
            blocker.Dispose();
        }
    }

    [TestMethod]
    public async Task QueuedUpdatesToSameFieldUseOperationOrder()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        TestSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
        OperationGate.Lease blocker = await runtime.AcquireSharedOperationForTestingAsync();

        try
        {
            Task first = runtime.UpdateSettingsAsync(new AppSettingsPatch(
                SubscriptionRefreshHours: SettingPatchValue.Set(31)));
            Task second = runtime.UpdateSettingsAsync(new AppSettingsPatch(
                SubscriptionRefreshHours: SettingPatchValue.Set(37)));

            blocker.Dispose();
            await Task.WhenAll(first, second);

            Assert.AreEqual(37, runtime.Settings.SubscriptionRefreshHours);
            Assert.AreEqual(37, settings.Settings.SubscriptionRefreshHours);
        }
        finally
        {
            blocker.Dispose();
        }
    }

    [TestMethod]
    public async Task ThemePatchPreservesActiveConfigurationProxyAndTunSettings()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        TestSettingsStore settings = new(new AppSettings());
        FakeSystemProxyController proxy = new(SystemProxyState.Off);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings, proxy);

        await runtime.UpdateSettingsAsync(new AppSettingsPatch(
            ActiveConfigurationId: SettingPatchValue.Set<string?>("profile"),
            SystemProxyEnabled: SettingPatchValue.Set(true),
            TunEnabled: SettingPatchValue.Set(true)));

        await runtime.UpdateSettingsAsync(new AppSettingsPatch(
            Theme: SettingPatchValue.Set("dark")));

        Assert.AreEqual("dark", runtime.Settings.Theme);
        Assert.AreEqual("profile", runtime.Settings.ActiveConfigurationId);
        Assert.IsTrue(runtime.Settings.SystemProxyEnabled);
        Assert.IsTrue(runtime.Settings.TunEnabled);
        Assert.AreEqual(runtime.Settings, settings.Settings);
        Assert.AreEqual(0, proxy.EnableCount);
    }

    [TestMethod]
    public async Task FailedQueuedSettingsApplicationRollsBackToLatestSettings()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        TestSettingsStore settings = new(new AppSettings());
        using RuntimeControllerHandler handler = new() { FailNextAllowLanEnable = true };
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
        await runtime.InitializeAsync();
        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        OperationGate.Lease blocker = await runtime.AcquireSharedOperationForTestingAsync();

        try
        {
            Task theme = runtime.UpdateSettingsAsync(new AppSettingsPatch(
                Theme: SettingPatchValue.Set("dark")));
            Task allowLan = runtime.UpdateSettingsAsync(new AppSettingsPatch(
                AllowLan: SettingPatchValue.Set(true)));

            blocker.Dispose();
            await theme;
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => allowLan);

            Assert.AreEqual("dark", runtime.Settings.Theme);
            Assert.IsFalse(runtime.Settings.AllowLan);
            Assert.AreEqual(runtime.Settings, settings.Settings);
            Assert.IsTrue(handler.RequestedPaths.Contains("/configs"));
        }
        finally
        {
            blocker.Dispose();
        }
    }

    [TestMethod]
    public async Task RuntimeRejectsInvalidSubscriptionRefreshInterval()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => runtime.UpdateSettingsAsync(new AppSettingsPatch(SubscriptionRefreshHours: SettingPatchValue.Set(0))));
    }

    [TestMethod]
    public async Task RuntimeRejectsInvalidPortSettings()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() => runtime.UpdateSettingsAsync(new AppSettingsPatch(HttpPort: SettingPatchValue.Set(0))));
    }

    [TestMethod]
    public async Task RuntimeRejectsDuplicatePorts()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.UpdateSettingsAsync(new AppSettingsPatch(HttpPort: SettingPatchValue.Set(runtime.Settings.MixedPort))));
    }

    [TestMethod]
    public async Task RuntimeRejectsInvalidLogLevel()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.UpdateSettingsAsync(new AppSettingsPatch(LogLevel: SettingPatchValue.Set("trace"))));
    }

    [TestMethod]
    public async Task EveryInvalidFieldIsRejectedBeforeRuntimeOrStorageChangesAndRecoveredFromDisk()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        SettingsStore store = new(paths);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: store);
        AppSettings original = runtime.Settings;
        await store.SaveAsync(original);
        byte[] previousBytes = await File.ReadAllBytesAsync(paths.SettingsFile);
        HashSet<string> backups = new(StringComparer.OrdinalIgnoreCase);
        foreach (AppSettings invalid in InvalidSettings(original))
        {
            AppSettingsPatch patch = AppSettingsPatch.Diff(original, invalid);
            await Assert.ThrowsAsync<ArgumentException>(() => runtime.UpdateSettingsAsync(patch));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(invalid));
            Assert.AreEqual(original, runtime.Settings);
            CollectionAssert.AreEqual(previousBytes, await File.ReadAllBytesAsync(paths.SettingsFile));

            byte[] rejected = JsonSerializer.SerializeToUtf8Bytes(invalid, JsonSerializerOptions.Web);
            await File.WriteAllBytesAsync(paths.SettingsFile, rejected);
            SettingsLoadResult recovered = await store.LoadWithStatusAsync();
            Assert.AreEqual(SettingsLoadStatus.Recovered, recovered.Status);
            Assert.AreEqual(new AppSettings(), recovered.Settings);
            string backup = Directory.EnumerateFiles(paths.LocalRoot, "settings.json.corrupt-*").Single(path => !backups.Contains(path));
            backups.Add(backup);
            CollectionAssert.AreEqual(rejected, await File.ReadAllBytesAsync(backup));
            await store.SaveAsync(original);
        }
    }

    private static IEnumerable<AppSettings> InvalidSettings(AppSettings original)
    {
        Func<int, AppSettings>[] ports = [port => original with { HttpPort = port },
            port => original with { SocksPort = port }, port => original with { MixedPort = port },
            port => original with { ControllerPort = port }];
        int[] values = [original.HttpPort, original.SocksPort, original.MixedPort, original.ControllerPort];
        for (int field = 0; field < ports.Length; field++)
        {
            foreach (int outside in new[] { int.MinValue, -1, 0, 65536, int.MaxValue }) { yield return ports[field](outside); }
            for (int other = 0; other < ports.Length; other++)
            {
                if (field != other) { yield return ports[field](values[other]); }
            }
        }
        foreach (int hours in new[] { int.MinValue, 0, 169, int.MaxValue }) { yield return original with { SubscriptionRefreshHours = hours }; }
        foreach (string invalid in new[] { "", " ", "unknown" })
        {
            yield return original with { Theme = invalid };
            yield return original with { Language = invalid };
            yield return original with { LogLevel = invalid };
            yield return original with { TunStack = invalid };
        }
        yield return original with { Theme = " NaKhImOv ", NakhimovUnlocked = false };
        yield return original with { ControllerPortConflictPolicy = (ControllerPortConflictPolicy)int.MaxValue };
        yield return original with { BypassList = new string('x', 4097) };
        yield return original with { BypassList = "one\r" };
        yield return original with { BypassList = "two\nthree" };
    }

    [TestMethod]
    public async Task InitializeSurfacesRecoveredSettingsWarning()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.SettingsFile, "{\"logLevel\":\"trace\"}");
        FakeSystemProxyController proxy = new FakeSystemProxyController(SystemProxyState.Off);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, null, proxy);

        await runtime.InitializeAsync();

        StringAssert.Contains(runtime.Snapshot.ErrorMessage, "设置文件已损坏", StringComparison.Ordinal);
        Assert.IsFalse(File.Exists(paths.SettingsFile));
        Assert.AreEqual(1, Directory.GetFiles(paths.LocalRoot, "settings.json.corrupt-*").Length);
    }
}
