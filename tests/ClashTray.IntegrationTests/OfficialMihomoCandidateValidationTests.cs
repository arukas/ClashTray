using ClashTray.Contracts;
using ClashTray.Core;
using ClashTray.Testing;

namespace ClashTray.IntegrationTests;

[TestClass]
public sealed class OfficialMihomoCandidateValidationTests
{
    [TestMethod]
    [TestCategory("RequiresOfficialMihomo")]
    public async Task LocalImportAndReloadAllowManagedDashboardAndRuleProviderInRuntimeDirectory()
    {
        string? executablePath = OfficialMihomoTestSupport.FindMihomoExecutable();
        if (executablePath is null)
        {
            Assert.Inconclusive(
                "Official Mihomo payload not found. Set CLASHTRAY_MIHOMO_PATH or build the packaging payload to run this test.");
            return;
        }

        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            paths.EnsureDirectories();
            Directory.CreateDirectory(paths.CoreRoot);
            Directory.CreateDirectory(paths.ExternalUiRoot);
            await File.WriteAllTextAsync(paths.ExternalUiEntryPoint, "<!doctype html>");
            File.Copy(executablePath, paths.ManagedCoreExecutable);
            string pinnedVersion = CoreUpdatePresets.PinnedVersion;
            string pinnedDownloadUri = CoreUpdatePresets.BuildOfficialDownloadUri(pinnedVersion).OriginalString;
            await File.WriteAllTextAsync(
                paths.ManagedCoreMetadata,
                $$"""
                {
                  "version": "{{pinnedVersion}}",
                  "downloadUri": "{{pinnedDownloadUri}}",
                  "archiveSha256": "{{CoreUpdatePresets.PinnedSha256}}",
                  "executableSha256": "0000000000000000000000000000000000000000000000000000000000000000"
                }
                """);

            string runtimeDirectory = paths.MihomoWorkingDirectory;
            Directory.CreateDirectory(runtimeDirectory);
            string provider = Path.Combine(runtimeDirectory, "local rules.yaml");
            await File.WriteAllTextAsync(provider, "payload: ['example.test']\n");
            string sourcePath = Path.Combine(root, "import.yml");
            string yaml = $"""
                rule-providers:
                  local:
                    type: file
                    behavior: domain
                    path: '{provider.Replace("'", "''", StringComparison.Ordinal)}'
                rules:
                - RULE-SET,local,DIRECT
                - MATCH,DIRECT
                """;
            await File.WriteAllTextAsync(sourcePath, yaml);
            AppSettings settings = new(
                HttpPort: 17890,
                SocksPort: 17891,
                MixedPort: 17892,
                ControllerPort: 17893);
            MihomoConfigurationCandidateValidator validator = new(
                paths,
                () => settings,
                () => paths.ManagedCoreExecutable);

            ConfigurationStore store = new(paths, candidateValidator: validator);
            ConfigurationProfile imported = await store.ImportLocalAsync(sourcePath);
            await store.ReloadAsync(imported);
            Assert.AreEqual(yaml, await File.ReadAllTextAsync(imported.Path));
            Assert.AreEqual(imported.Id, (await store.ListAsync()).Single().Id);
            Assert.IsFalse(Directory.EnumerateFiles(runtimeDirectory, "candidate-config-*.yaml").Any());
        });
    }
}
