using System.Diagnostics.CodeAnalysis;

namespace ClashTray.Core;

// The installer ships complete mihomo geo databases under %ProgramData%\ClashTray\geo.
// A missing database is copied into the Mihomo home directory before the first
// validation or core start so a fresh install never needs to download it first.
// Existing files are never overwritten: Mihomo's own geo auto-update replaces
// them with newer data once the core runs.
public static class BundledGeoData
{
    // Names match constant/path.go in Mihomo: GeoIP(), GeoSite(), MMDB() and ASN().
    public static readonly IReadOnlyList<string> FileNames =
        ["GeoIP.dat", "GeoSite.dat", "Country.mmdb", "ASN.mmdb"];

    private const long MaximumFileBytes = 128L * 1024 * 1024;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Seeding is best effort; a missing or unreadable bundled file must never block validation or startup.")]
    public static void EnsureProvisioned(AppPaths paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();

        string sourceRoot = paths.BundledGeoRoot;
        if (!Directory.Exists(sourceRoot) || CorePathPolicy.HasReparsePointOnPath(sourceRoot, paths.ProgramRoot))
        {
            return;
        }

        string targetRoot = paths.MihomoWorkingDirectory;
        try
        {
            Directory.CreateDirectory(targetRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string fileName in FileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = Path.Combine(sourceRoot, fileName);
            string destination = Path.Combine(targetRoot, fileName);
            try
            {
                if (File.Exists(destination) || !File.Exists(source))
                {
                    continue;
                }

                long length = new FileInfo(source).Length;
                if (length == 0 || length > MaximumFileBytes
                    || File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                CopyWithoutOverwrite(source, destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another writer may have seeded the file first, or the current
                // user may lack access to the runtime directory. In either case
                // validation and startup continue with whatever is present.
            }
        }
    }

    private static void CopyWithoutOverwrite(string source, string destination)
    {
        string temporary = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(source, temporary, overwrite: false);
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
