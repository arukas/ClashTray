using ClashTray.Testing;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeConfigBuilderRuntimeTests
{
    [TestMethod]
    public async Task EscapedManagedKeysUseTheSameDecoderAsListenerAnalysis()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "source.yaml");
        string destination = Path.Combine(root, "active.yaml");
        const string yaml = "\"external-\\u0063ontroller\": 0.0.0.0:9191\n"
            + "\"se\\x63ret\": old\n\"t\\U00000075n\":\n  \"\\x65nable\": true\n"
            + "\"d\\u006es\":\n    enable: true\n    listen: 127.0.0.1:15359\nproxies: []\n";
        await File.WriteAllTextAsync(source, yaml);
        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(TunEnabled: false));
            string generated = await File.ReadAllTextAsync(destination);
            Assert.IsFalse(generated.Contains("0.0.0.0:9191", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("old", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("enable\": true", StringComparison.Ordinal));
            StringAssert.Contains(generated, "external-controller: 127.0.0.1:9090", StringComparison.Ordinal);
            StringAssert.Contains(generated, "secret: ''", StringComparison.Ordinal);
            MihomoEffectiveListenerPlan plan = await MihomoListenerPlanAnalyzer.AnalyzeEffectiveFileAsync(destination);
            Assert.IsTrue(plan.IsComplete, plan.Warning);
            Assert.AreEqual(2, plan.AdditionalListenerPlan.Bindings.Count);
            Assert.AreEqual(yaml, await File.ReadAllTextAsync(source));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ControllerCandidateRewritePreservesOtherListenersAndForcesLoopbackEmptySecret()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "runtime", "active.yaml");
        string candidate = Path.Combine(root, "runtime", "candidate.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        await File.WriteAllTextAsync(
            source,
            "external-controller: 0.0.0.0:9191\nsecret: 'old'\nmixed-port: 7890\n"
            + "dns:\n  listen: 127.0.0.1:5353\ncustom-listener:\n  port: 5354\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildControllerCandidateAsync(source, candidate, 52341);
            string generated = await File.ReadAllTextAsync(candidate);

            StringAssert.Contains(generated, "external-controller: 127.0.0.1:52341", StringComparison.Ordinal);
            StringAssert.Contains(generated, "secret: ''", StringComparison.Ordinal);
            StringAssert.Contains(generated, "mixed-port: 7890", StringComparison.Ordinal);
            StringAssert.Contains(generated, "listen: 127.0.0.1:5353", StringComparison.Ordinal);
            StringAssert.Contains(generated, "port: 5354", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("0.0.0.0:9191", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("secret: 'old'", StringComparison.Ordinal));
            Assert.AreEqual("external-controller: 0.0.0.0:9191\nsecret: 'old'\nmixed-port: 7890\n"
                + "dns:\n  listen: 127.0.0.1:5353\ncustom-listener:\n  port: 5354\nproxies: []\n",
                await File.ReadAllTextAsync(source));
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
    public async Task RuntimeConfigBuilderReplacesManagedSettings()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(source, "external-controller: 0.0.0.0:9999\nsecret: old\nmixed-port: 1111\nallow-lan: true\nipv6: true\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(ControllerPort: 9191, MixedPort: 8899));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, "external-controller: 127.0.0.1:9191", StringComparison.Ordinal);
            StringAssert.Contains(generated, "mixed-port: 8899", StringComparison.Ordinal);
            StringAssert.Contains(generated, "allow-lan: false", StringComparison.Ordinal);
            StringAssert.Contains(generated, "ipv6: false", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("0.0.0.0:9999", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("secret: old", StringComparison.Ordinal));
            StringAssert.Contains(generated, "secret: ''", StringComparison.Ordinal);
            Assert.IsFalse(File.Exists(Path.Combine(paths.LocalRoot, "controller-secret.bin")));
            Assert.IsFalse(generated.Contains("allow-lan: true", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("ipv6: true", StringComparison.Ordinal));
            Assert.AreEqual(
                0,
                Directory.EnumerateFiles(Path.GetDirectoryName(destination)!, "*.tmp").Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderAddsBundledExternalUiAndRemovesRemoteUiSettings()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        Directory.CreateDirectory(paths.ExternalUiRoot);
        await File.WriteAllTextAsync(paths.ExternalUiEntryPoint, "<!doctype html>");
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(
            source,
            "external-ui: old-ui\nexternal-ui-name: old\nexternal-ui-url: https://example.com/ui.zip\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(
                source,
                destination,
                new AppSettings(ControllerPort: 9191),
                externalUiPath: paths.ExternalUiRoot);
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, $"external-ui: '{paths.ExternalUiRoot}'", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("external-ui: old-ui", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("external-ui-name:", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("external-ui-url:", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderSkipsExternalUiWhenBundledEntryPointIsMissing()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(source, "external-ui: remote-ui\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(
                source,
                destination,
                new AppSettings(ControllerPort: 9191),
                externalUiPath: paths.ExternalUiRoot);
            string generated = await File.ReadAllTextAsync(destination);

            Assert.IsFalse(generated.Contains("external-ui:", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderPreservesInlineProxyGroupWithoutAddingFilters()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(
            source,
            """
            proxies:
              - { name: US-1, type: direct }
              - { name: US-2, type: direct }
              - { name: JP-1, type: direct }
            proxy-groups:
              - { name: 美国常用, type: select, proxies: [自动选择, US-1] }
            """);

        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(ControllerPort: 9191));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, "- { name: 美国常用, type: select, proxies: [自动选择, US-1] }", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("include-all:", StringComparison.Ordinal));
            Assert.IsFalse(generated.Contains("filter:", StringComparison.Ordinal));
            string original = await File.ReadAllTextAsync(source);
            StringAssert.StartsWith(generated, original.ReplaceLineEndings(Environment.NewLine), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderPreservesExistingProxyGroupFilter()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(
            source,
            """
            proxies:
              - name: US-1
                type: direct
            proxy-groups:
              - name: 美国常用
                type: select
                include-all: false
                filter: old-filter
                proxies:
                  - 自动选择
            """);

        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(ControllerPort: 9191));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, "include-all: false", StringComparison.Ordinal);
            StringAssert.Contains(generated, "filter: old-filter", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("include-all: true", StringComparison.Ordinal));
            string original = await File.ReadAllTextAsync(source);
            StringAssert.StartsWith(generated, original.ReplaceLineEndings(Environment.NewLine), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderPreservesNestedPortFields()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(
            source,
            "proxies:\n  - name: node\n    server: example.com\n    port: 443\nport: 1000\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(HttpPort: 8899, ControllerPort: 9191));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, "    port: 443", StringComparison.Ordinal);
            StringAssert.Contains(generated, "port: 8899", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("port: 1000", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderProgramTunSettingOverridesProfile()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(
            source,
            "tun:\n  enable: true\n  stack: system\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(
                source,
                destination,
                new AppSettings(ControllerPort: 9191, TunEnabled: false));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, $"tun:{Environment.NewLine}  enable: false{Environment.NewLine}  stack: system", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("enable: true", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderAddsNestedSafeTunOverrideWhenEnableIsMissing()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(root, "source.yaml");
        string destination = Path.Combine(root, "runtime.yaml");
        await File.WriteAllTextAsync(source, "tun:\n  stack: system\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildForCoreStartAsync(
                source,
                destination,
                new AppSettings(ControllerPort: 9191, TunEnabled: true),
                externalUiPath: null);
            string generated = (await File.ReadAllTextAsync(destination)).Replace("\r\n", "\n", StringComparison.Ordinal);

            StringAssert.Contains(generated, "tun:\n  stack: system\n  enable: false\nproxies: []", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("\nenable: false\n", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderProgramTunSettingOverridesInlineProfile()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        await File.WriteAllTextAsync(source, "tun: { enable: true, stack: system }\nproxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(
                source,
                destination,
                new AppSettings(ControllerPort: 9191, TunEnabled: false));
            string generated = await File.ReadAllTextAsync(destination);

            StringAssert.Contains(generated, "tun: { enable: false, stack: system }", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("enable: true", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task RuntimeConfigBuilderEnablesGeoAutoUpdateAndReplacesProfileValues()
    {
        string root = Path.Combine(Path.GetTempPath(), "ClashTrayTests", Guid.NewGuid().ToString("N"));
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        string source = Path.Combine(paths.ConfigurationsRoot, "source.yaml");
        string destination = Path.Combine(paths.RuntimeRoot, "mihomo", "active.yaml");
        string candidate = Path.Combine(paths.RuntimeRoot, "mihomo", "candidate.yaml");
        await File.WriteAllTextAsync(
            source,
            "geo-auto-update: false\n"
            + "'geo-update-interval': 6\n"
            + "geox-url:\n  geoip: https://example.test/geoip.dat\n"
            + "proxies: []\n");

        try
        {
            await RuntimeConfigBuilder.BuildAsync(source, destination, new AppSettings(ControllerPort: 9191));
            string generated = await File.ReadAllTextAsync(destination);

            Assert.AreEqual(1, CountRootKey(generated, "geo-auto-update"));
            Assert.AreEqual(1, CountRootKey(generated, "geo-update-interval"));
            StringAssert.Contains(generated, "geo-auto-update: true", StringComparison.Ordinal);
            StringAssert.Contains(generated, "geo-update-interval: 24", StringComparison.Ordinal);
            Assert.IsFalse(generated.Contains("geo-auto-update: false", StringComparison.Ordinal));
            StringAssert.Contains(generated, "geox-url:", StringComparison.Ordinal);
            StringAssert.Contains(generated, "https://example.test/geoip.dat", StringComparison.Ordinal);

            await RuntimeConfigBuilder.BuildForCoreStartAsync(
                source, destination, new AppSettings(ControllerPort: 9191), externalUiPath: null);
            generated = await File.ReadAllTextAsync(destination);
            Assert.AreEqual(1, CountRootKey(generated, "geo-auto-update"));
            Assert.AreEqual(1, CountRootKey(generated, "geo-update-interval"));
            StringAssert.Contains(generated, "geo-auto-update: true", StringComparison.Ordinal);
            StringAssert.Contains(generated, "geo-update-interval: 24", StringComparison.Ordinal);

            await RuntimeConfigBuilder.BuildControllerCandidateAsync(destination, candidate, 52341);
            string controllerCandidate = await File.ReadAllTextAsync(candidate);
            Assert.AreEqual(1, CountRootKey(controllerCandidate, "geo-auto-update"));
            Assert.AreEqual(1, CountRootKey(controllerCandidate, "geo-update-interval"));
            StringAssert.Contains(controllerCandidate, "geo-auto-update: true", StringComparison.Ordinal);
            StringAssert.Contains(controllerCandidate, "geo-update-interval: 24", StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static int CountRootKey(string yaml, string key) =>
        yaml.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Count(line => System.Text.RegularExpressions.Regex.IsMatch(
                line,
                $@"^(?:{System.Text.RegularExpressions.Regex.Escape(key)}|['""]{System.Text.RegularExpressions.Regex.Escape(key)}['""])\s*:",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant));

    [TestMethod]
    public async Task RunningCoreUsesProgramNetworkSettingsOverControllerConfig()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "program"));
        using RuntimeControllerHandler handler = new RuntimeControllerHandler();
        using HttpClient httpClient = new HttpClient(handler);
        MihomoApiClient api = new MihomoApiClient(httpClient, new Uri("http://127.0.0.1:9090/"), "test-secret");
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        runtime.AttachControllerForTesting(api, usingServiceCore: false);
        await runtime.UpdateSettingsAsync(new AppSettingsPatch(AllowLan: SettingPatchValue.Set(true), Ipv6: SettingPatchValue.Set(false)));

        Assert.IsTrue(handler.AllowLan);
        Assert.IsFalse(handler.Ipv6);
        Assert.AreEqual(1, handler.NetworkPatchCount);
    }
}
