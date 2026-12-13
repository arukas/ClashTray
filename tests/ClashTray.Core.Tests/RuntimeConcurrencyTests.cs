using ClashTray.Testing;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeConcurrencyTests
{
    [TestMethod]
    public async Task ControllerOperationsAreSerialized()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using DelayControllerHandler handler = new DelayControllerHandler(holdFirstRequest: true);
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        Task<int?> first = runtime.TestProxyDelayAsync("node");
        await handler.FirstRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Task<int?> second = runtime.TestProxyDelayAsync("node");
        await Task.Delay(TimeSpan.FromMilliseconds(50));

        Assert.AreEqual(1, handler.MaxInFlight);
        handler.ReleaseFirstRequest();
        int?[] results = await Task.WhenAll(first, second);

        CollectionAssert.AreEqual(new int?[] { 10, 10 }, results);
        Assert.AreEqual(1, handler.MaxInFlight);
    }

    [TestMethod]
    public async Task ProxyDelayDoesNotHoldLocalMutationLane()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using DelayControllerHandler handler = new(holdFirstRequest: true);
        using HttpClient httpClient = new(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        try
        {
            runtime.AttachControllerForTesting(api, usingServiceCore: false);
            Task<int?> delay = runtime.TestProxyDelayAsync("node");
            await handler.FirstRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Task modeChange = runtime.SetModeAsync(ProxyMode.Direct);
            await handler.ModePatchEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsFalse(delay.IsCompleted);

            handler.ReleaseFirstRequest();
            Assert.AreEqual(10, await delay.WaitAsync(TimeSpan.FromSeconds(2)));
            await modeChange.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            handler.ReleaseFirstRequest();
        }
    }

    [TestMethod]
    public async Task ControllerOperationRejectsResultFromReplacedSession()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using DelayControllerHandler oldHandler = new DelayControllerHandler(holdFirstRequest: false);
        using DelayControllerHandler replacementHandler = new DelayControllerHandler(holdFirstRequest: false);
        using HttpClient oldHttpClient = new HttpClient(oldHandler);
        using HttpClient replacementHttpClient = new HttpClient(replacementHandler);
        MihomoApiClient oldApi = new MihomoApiClient(oldHttpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
        MihomoApiClient replacementApi = new MihomoApiClient(
            replacementHttpClient,
            new Uri("http://127.0.0.1:9090/"),
            string.Empty);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        oldHandler.BeforeFirstRequest = () =>
            runtime.AttachControllerForTesting(replacementApi, usingServiceCore: false);
        runtime.AttachControllerForTesting(oldApi, usingServiceCore: false);

        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => runtime.TestProxyDelayAsync("node"));

        Assert.AreEqual("测速期间核心会话已切换，请重新测速。", exception.Message);
    }

    [TestMethod]
    public async Task ManualRefreshDoesNotHoldMutationLane()
    {
        foreach (ProxyMode target in Enum.GetValues<ProxyMode>())
        {
            await using TestFixtureDirectory fixtureDirectory = new();
            string root = fixtureDirectory.Root;
            AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
            using RuntimeControllerHandler handler = new RuntimeControllerHandler
            {
                HoldFirstVersionRequest = true
            };
            using HttpClient httpClient = new HttpClient(handler);
            MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), string.Empty);
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

            runtime.AttachControllerForTesting(api, usingServiceCore: false);
            Task refresh = runtime.RefreshDataAsync();
            await handler.FirstVersionRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Task modeChange = runtime.SetModeAsync(target);
            try
            {
                await handler.ModePatchEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.IsFalse(refresh.IsCompleted);
            }
            finally
            {
                handler.ReleaseFirstVersionRequest();
            }
            await Task.WhenAll(refresh, modeChange);

            Assert.AreEqual(1, handler.ModePatchCount);
            Assert.AreEqual(target, handler.Mode);
            Assert.AreEqual(target, runtime.Snapshot.Core.Mode);
        }
    }

    [TestMethod]
    public async Task SharedDelayWaitersObserveOnlyTheirOriginalControllerGeneration()
    {
        for (int scenario = 0; scenario < 8; scenario++)
        {
            bool replace = (scenario & 4) != 0;
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
            using DelayControllerHandler handler = new(true);
            using HttpClient client = new(handler);
            using DelayControllerHandler replacement = new(false);
            using HttpClient next = new(replacement);
            Uri origin = new("http://127.0.0.1:9090/");
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
            runtime.AttachControllerForTesting(new(client, origin, ""), false);
            Task<int?> first = runtime.TestProxyDelayAsync("node");
            using CancellationTokenSource left = new();
            using CancellationTokenSource right = new();
            Task<int?>[] followers;
            try
            {
                await handler.FirstRequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                followers = [runtime.TestProxyDelayAsync("node", left.Token), runtime.TestProxyDelayAsync("node", right.Token)];
                if ((scenario & 1) != 0) { await left.CancelAsync(); }
                if ((scenario & 2) != 0) { await right.CancelAsync(); }
                if (replace) { runtime.AttachControllerForTesting(new(next, origin, ""), false); }
            }
            finally
            {
                handler.ReleaseFirstRequest();
            }
            Task<int?>[] calls = [.. followers, first];
            for (int i = 0; i < calls.Length; i++)
            {
                Task<int?> result = calls[i].WaitAsync(TimeSpan.FromSeconds(3));
                if (i < 2 && (scenario & (1 << i)) != 0)
                {
                    await Assert.ThrowsAsync<OperationCanceledException>(() => result);
                }
                else if (replace)
                {
                    await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => result);
                }
                else
                {
                    Assert.AreEqual(10, await result);
                }
            }
            Assert.AreEqual(1, handler.MaxInFlight);
            Assert.AreEqual(1, handler.RequestCount);
            Assert.AreEqual(0, replacement.RequestCount);
            Assert.AreEqual(10, await runtime.TestProxyDelayAsync("node").WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.AreEqual(replace ? 1 : 2, handler.RequestCount);
            Assert.AreEqual(replace ? 1 : 0, replacement.RequestCount);
        }
    }

    [TestMethod]
    public async Task PageDemandChangesCannotCommitOrWaitOnBlockedRuntimeWrites()
    {
        foreach (string operation in new[] { "reload", "delete", "install" })
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
            BlockingInstallService service = new();
            BlockingSettingsStore settings = new(new());
            BlockingCandidateValidator validator = new();
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, service, settings,
                new FakeSystemProxyController(SystemProxyState.Off), validator);
            await runtime.ImportLocalConfigurationAsync(await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "sample.yaml"));
            ConfigurationProfile profile = runtime.Snapshot.Configurations.Single(item => item.IsActive);
            TimeSpan limit = TimeSpan.FromSeconds(4);
            Task write;
            Task entered;
            switch (operation)
            {
                case "reload":
                    validator.BlockNextValidation();
                    entered = validator.ValidationEntered.Task;
                    write = runtime.ReloadConfigurationAsync(profile);
                    break;
                case "delete":
                    settings.BlockNextSave();
                    entered = settings.SaveEntered.Task;
                    write = runtime.DeleteConfigurationAsync(profile);
                    break;
                default:
                    entered = service.InstallEntered.Task;
                    write = runtime.InstallCoreUpdateAsync(new CoreUpdateManifest("v1.19.30",
                        new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.30.zip"),
                        new string('0', 64)));
                    break;
            }
            try
            {
                await entered.WaitAsync(limit);
                foreach (ControllerPanelPage page in Enum.GetValues<ControllerPanelPage>())
                {
                    foreach (bool visible in new[] { false, true })
                    {
                        runtime.SetPanelRefreshContext(visible, page);
                        await Task.WhenAll(runtime.RefreshPanelDataAsync(), runtime.RefreshDataAsync()).WaitAsync(limit);
                        Assert.IsFalse(write.IsCompleted, $"{operation} {page} {visible}");
                        Assert.AreEqual(profile.Id, runtime.Snapshot.Configurations.Single(item => item.IsActive).Id);
                    }
                }
            }
            finally
            {
                validator.ReleaseValidation();
                settings.ReleaseSave();
                service.ReleaseInstall();
                await write.WaitAsync(limit);
            }
            Assert.AreEqual(operation == "delete" ? 0 : 1, runtime.Snapshot.Configurations.Count);
            Assert.AreEqual(operation == "install" ? 1 : 0, service.InstallRequestCount);
        }
    }

    [TestMethod]
    public async Task CoreUpdateRejectsUnapprovedReleaseBeforeCallingService()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingInstallService service = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, service, null);

        try
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => runtime.InstallCoreUpdateAsync(new CoreUpdateManifest(
                "v1.19.31",
                new Uri("https://github.com/example-owner/example-repo/raw/MetaCubeX/mihomo/releases/download/v1.19.31/mihomo-windows-amd64-v1.19.31.zip"),
                string.Empty)));

            Assert.AreEqual(0, service.InstallRequestCount);
            Assert.IsFalse(service.InstallEntered.Task.IsCompleted);
            Assert.IsFalse(File.Exists(paths.ManagedCoreExecutable));
        }
        finally
        {
            service.ReleaseInstall();
        }
    }

    [TestMethod]
    public async Task CoreUpdateDoesNotHoldReadRefreshBehindInstall()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingInstallService service = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            service,
            null);
        Task? update = null;
        Task? refresh = null;

        try
        {
            update = runtime.InstallCoreUpdateAsync(new CoreUpdateManifest(
                "v1.19.30",
                new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.30/mihomo-windows-amd64-v1.19.30.zip"),
                new string('0', 64)));
            await service.InstallEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            refresh = runtime.RefreshDataAsync();
            await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.IsTrue(update is { IsCompleted: false });

            service.ReleaseInstall();
            await Task.WhenAll(update, refresh);
        }
        finally
        {
            service.ReleaseInstall();
            if (update is not null)
            {
                await update.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (refresh is not null)
            {
                await refresh.WaitAsync(TimeSpan.FromSeconds(2));
            }

        }
    }

    [TestMethod]
    public async Task EveryCanceledSubsetOfQueuedRuleResumeAndSelectionCommandsPreservesConfirmedState()
    {
        for (int canceled = 0; canceled < 8; canceled++)
        {
            await using TestFixtureDirectory fixture = new();
            AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "program"));
            ConfigurationStore profiles = new(paths);
            ConfigurationProfile profile = await profiles.ImportLocalAsync(
                await RuntimeTestHelpers.WriteConfigAsync(fixture.Root, "sample.yaml"), "Sample");
            BlockingSettingsStore settings = new(new());
            await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, settingsStore: settings,
                candidateValidator: new AcceptingCandidateValidator());
            await runtime.InitializeAsync();
            settings.BlockNextSave();
            Task saving = runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));
            using CancellationTokenSource rule = new();
            using CancellationTokenSource resume = new();
            using CancellationTokenSource selection = new();
            try
            {
                await settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Task[] waiting = [
                    runtime.UpdateNetworkSwitchRulesAsync(new(true, profile.Id, []), rule.Token),
                    runtime.ClearNetworkSwitchManualOverrideAsync(resume.Token),
                    runtime.SetActiveConfigurationAsync(profile.Id, selection.Token)];
                Assert.IsTrue(waiting.All(task => !task.IsCompleted));
                CancellationTokenSource[] sources = [rule, resume, selection];
                for (int i = 0; i < sources.Length; i++)
                {
                    if ((canceled & (1 << i)) != 0)
                    {
                        await sources[i].CancelAsync();
                        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting[i].WaitAsync(TimeSpan.FromSeconds(3)));
                    }
                }
                Assert.IsFalse(File.Exists(paths.NetworkRulesFile));
                Assert.IsNull(settings.Settings.ActiveConfigurationId);
                settings.ReleaseSave();
                await saving;
                await Task.WhenAll(waiting.Where((_, i) => (canceled & (1 << i)) == 0)).WaitAsync(TimeSpan.FromSeconds(3));
                Assert.AreEqual((canceled & 1) == 0, (await new NetworkRuleStore(paths).LoadAsync()).Rules.AutomaticSwitchingEnabled);
                Assert.AreEqual((canceled & 4) == 0 ? profile.Id : null, settings.Settings.ActiveConfigurationId);
                Assert.AreEqual(settings.Settings.ActiveConfigurationId, runtime.Snapshot.Configurations.SingleOrDefault(row => row.IsActive)?.Id);
                Assert.AreEqual("dark", settings.Settings.Theme);
            }
            finally
            {
                settings.ReleaseSave();
                await saving;
            }
        }
    }

    [TestMethod]
    public async Task NetworkSwitchRuleSaveWaitsForSettingsOperation()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingSettingsStore settings = new(new AppSettings());
        FakeSystemProxyController proxy = new(SystemProxyState.Off);
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings, proxy);
        Task? settingsUpdate = null;
        Task? rulesUpdate = null;

        try
        {
            await runtime.InitializeAsync();
            settings.BlockNextSave();
            settingsUpdate = runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));
            await settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            rulesUpdate = runtime.UpdateNetworkSwitchRulesAsync(
                new NetworkSwitchRuleSet(false, null, []));
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            Assert.IsFalse(rulesUpdate.IsCompleted);

            settings.ReleaseSave();
            await Task.WhenAll(settingsUpdate, rulesUpdate);
            Assert.IsFalse(runtime.NetworkSwitchRules.AutomaticSwitchingEnabled);
        }
        finally
        {
            settings.ReleaseSave();
            if (settingsUpdate is not null)
            {
                await settingsUpdate.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (rulesUpdate is not null)
            {
                await rulesUpdate.WaitAsync(TimeSpan.FromSeconds(2));
            }

        }
    }

    [TestMethod]
    public async Task NetworkSwitchManualOverrideClearWaitsForSettingsOperation()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        BlockingSettingsStore settings = new(new AppSettings());
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, null, null, settings);
        Task? settingsUpdate = null;
        Task? clearOverride = null;

        try
        {
            await runtime.InitializeAsync();
            settings.BlockNextSave();
            settingsUpdate = runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));
            await settings.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            clearOverride = runtime.ClearNetworkSwitchManualOverrideAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            Assert.IsFalse(clearOverride.IsCompleted);

            settings.ReleaseSave();
            await Task.WhenAll(settingsUpdate, clearOverride);
        }
        finally
        {
            settings.ReleaseSave();
            if (settingsUpdate is not null)
            {
                await settingsUpdate.WaitAsync(TimeSpan.FromSeconds(2));
            }

            if (clearOverride is not null)
            {
                await clearOverride.WaitAsync(TimeSpan.FromSeconds(2));
            }

        }
    }

    [TestMethod]
    public async Task CoreUpdaterRejectsUnapprovedSourceBeforeNetworkAccess()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        using CoreUpdater updater = new CoreUpdater(paths);

        try
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => updater.DownloadAndInstallAsync(
                new CoreUpdateManifest("v0", new Uri("https://example.com/mihomo.zip"), new string('0', 64))));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
