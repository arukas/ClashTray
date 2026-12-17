using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class BundledGeoDataTests
{
    [TestMethod]
    public async Task SeedsEveryMissingGeoFileIntoTheMihomoWorkingDirectory()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            Directory.CreateDirectory(paths.BundledGeoRoot);
            string[] expected = ["GeoIP.dat", "GeoSite.dat", "Country.mmdb", "ASN.mmdb"];
            foreach (string name in expected)
            {
                await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, name), $"bundled {name}");
            }

            Assert.IsFalse(Directory.Exists(paths.MihomoWorkingDirectory));
            BundledGeoData.EnsureProvisioned(paths);

            foreach (string name in expected)
            {
                Assert.AreEqual(
                    $"bundled {name}",
                    await File.ReadAllTextAsync(Path.Combine(paths.MihomoWorkingDirectory, name)));
            }

            Assert.IsEmpty(Directory.EnumerateFiles(paths.MihomoWorkingDirectory, "*.tmp"));
        });
    }

    [TestMethod]
    public async Task ExistingRuntimeFilesAreNeverOverwrittenByBundledData()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            Directory.CreateDirectory(paths.BundledGeoRoot);
            Directory.CreateDirectory(paths.MihomoWorkingDirectory);
            await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, "GeoIP.dat"), "bundled old");
            await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, "GeoSite.dat"), "bundled site");
            await File.WriteAllTextAsync(Path.Combine(paths.MihomoWorkingDirectory, "GeoIP.dat"), "auto-updated new");

            BundledGeoData.EnsureProvisioned(paths);

            Assert.AreEqual(
                "auto-updated new",
                await File.ReadAllTextAsync(Path.Combine(paths.MihomoWorkingDirectory, "GeoIP.dat")));
            Assert.AreEqual(
                "bundled site",
                await File.ReadAllTextAsync(Path.Combine(paths.MihomoWorkingDirectory, "GeoSite.dat")));
            Assert.IsFalse(File.Exists(Path.Combine(paths.MihomoWorkingDirectory, "Country.mmdb")));
            Assert.IsFalse(File.Exists(Path.Combine(paths.MihomoWorkingDirectory, "ASN.mmdb")));
        });
    }

    [TestMethod]
    public async Task MissingOrUnusableBundledFilesAreSkippedWithoutFailing()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));

            // No bundled directory at all (e.g. developer run without the installer payload).
            BundledGeoData.EnsureProvisioned(paths);
            Assert.IsFalse(Directory.Exists(paths.MihomoWorkingDirectory));

            Directory.CreateDirectory(paths.BundledGeoRoot);
            await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, "GeoIP.dat"), string.Empty);
            await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, "GeoSite.dat"), "bundled site");

            BundledGeoData.EnsureProvisioned(paths);

            Assert.IsFalse(File.Exists(Path.Combine(paths.MihomoWorkingDirectory, "GeoIP.dat")));
            Assert.AreEqual(
                "bundled site",
                await File.ReadAllTextAsync(Path.Combine(paths.MihomoWorkingDirectory, "GeoSite.dat")));
        });
    }

    [TestMethod]
    public async Task RepeatedProvisioningIsIdempotentAndLeavesNoTemporaryFiles()
    {
        string root = TestFixtureDirectory.Create();
        await TestFixtureDirectory.RunAsync(root, async () =>
        {
            AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
            Directory.CreateDirectory(paths.BundledGeoRoot);
            await File.WriteAllTextAsync(Path.Combine(paths.BundledGeoRoot, "GeoIP.dat"), "bundled");

            BundledGeoData.EnsureProvisioned(paths);
            File.SetLastWriteTimeUtc(Path.Combine(paths.MihomoWorkingDirectory, "GeoIP.dat"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            BundledGeoData.EnsureProvisioned(paths);

            Assert.AreEqual(
                new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                File.GetLastWriteTimeUtc(Path.Combine(paths.MihomoWorkingDirectory, "GeoIP.dat")));
            string[] remaining = ["GeoIP.dat"];
            CollectionAssert.AreEqual(
                remaining,
                Directory.EnumerateFiles(paths.MihomoWorkingDirectory).Select(Path.GetFileName).ToArray());
        });
    }

    [TestMethod]
    public void FileNamesMatchTheMihomoGeoDatabaseNames()
    {
        string[] expected = ["GeoIP.dat", "GeoSite.dat", "Country.mmdb", "ASN.mmdb"];
        CollectionAssert.AreEqual(expected, BundledGeoData.FileNames.ToArray());
    }
}
