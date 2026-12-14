using System.IO.Compression;
using System.Security.Cryptography;
using ClashTray.Core;

namespace ClashTray.IntegrationTests;

internal static class OfficialMihomoTestSupport
{
    private const long MaximumPinnedArchiveBytes = 128L * 1024 * 1024;
    internal static string PinnedArchiveSha256 => BundledMihomo.ArchiveSha256;

    public static string? FindVerifiedMihomoArchive()
    {
        bool required = string.Equals(
            Environment.GetEnvironmentVariable("CLASHTRAY_MIHOMO_REQUIRED"),
            "true",
            StringComparison.OrdinalIgnoreCase);
        string? configured = Environment.GetEnvironmentVariable("CLASHTRAY_MIHOMO_ARCHIVE_PATH");
        if (string.IsNullOrWhiteSpace(configured) || !File.Exists(configured))
        {
            if (required)
            {
                throw new InvalidOperationException(
                    "CLASHTRAY_MIHOMO_REQUIRED is true, but a verified CLASHTRAY_MIHOMO_ARCHIVE_PATH was not supplied.");
            }

            configured = FindPackagingFile(Path.Combine(".stage", $"mihomo-windows-amd64-{BundledMihomo.Version}.zip"));
            if (configured is null) { return null; }
        }

        string fullPath = Path.GetFullPath(configured);
        if (new FileInfo(fullPath).Length > MaximumPinnedArchiveBytes)
        {
            throw new InvalidDataException("The supplied official Mihomo archive exceeds the controlled archive size limit.");
        }

        using FileStream stream = File.OpenRead(fullPath);
        string actualSha256 = Convert.ToHexString(SHA256.HashData(stream));
        if (!actualSha256.Equals(PinnedArchiveSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The supplied official Mihomo archive does not match its pinned SHA-256.");
        }

        return fullPath;
    }
    public static string? FindMihomoExecutable()
    {
        bool required = string.Equals(
            Environment.GetEnvironmentVariable("CLASHTRAY_MIHOMO_REQUIRED"),
            "true",
            StringComparison.OrdinalIgnoreCase);
        string? configured = Environment.GetEnvironmentVariable("CLASHTRAY_MIHOMO_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
            {
                return Path.GetFullPath(configured);
            }

            if (required)
            {
                throw new InvalidOperationException(
                    "CLASHTRAY_MIHOMO_REQUIRED is true, but the explicitly supplied Mihomo executable does not exist.");
            }
        }
        else if (required)
        {
            throw new InvalidOperationException(
                "CLASHTRAY_MIHOMO_REQUIRED is true, but CLASHTRAY_MIHOMO_PATH was not supplied.");
        }

        string? archive = FindVerifiedMihomoArchive();
        string? staged = FindPackagingFile(Path.Combine(".stage", "payload", "Core", "mihomo.exe"));
        string? packaged = FindPackagingFile(Path.Combine("out", "payload-local-full", "Core", "mihomo.exe"));
        return SelectPackagedExecutable(archive, staged, packaged);
    }

    internal static string? SelectPackagedExecutable(string? verifiedArchive, string? staged, string? packaged)
    {
        if (staged is null && packaged is null) { return null; }
        if (verifiedArchive is null)
        {
            throw new InvalidDataException(
                $"Cannot verify the local Mihomo payload against {BundledMihomo.Version}. Run packaging/Test-OfficialMihomo.ps1 or rebuild the packaging payload.");
        }

        using ZipArchive zip = ZipFile.OpenRead(verifiedArchive);
        ZipArchiveEntry entry = zip.Entries.Single(item => item.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        using Stream payload = entry.Open();
        byte[] expected = SHA256.HashData(payload);
        foreach (string? candidate in new[] { staged, packaged })
        {
            if (candidate is null) { continue; }
            using FileStream executable = File.OpenRead(candidate);
            if (SHA256.HashData(executable).AsSpan().SequenceEqual(expected)) { return candidate; }
        }

        throw new InvalidDataException("Local Mihomo executables differ from the pinned archive. Rebuild the packaging payload.");
    }

    private static string? FindPackagingFile(string relativePath)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "packaging", relativePath);
            if (File.Exists(candidate)) { return candidate; }
        }
        return null;
    }
}
