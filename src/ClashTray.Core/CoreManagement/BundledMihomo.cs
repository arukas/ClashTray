using System.Text.Json;

namespace ClashTray.Core;

public static class BundledMihomo
{
    private static readonly MihomoReleaseMetadata Metadata = ReadMetadata();

    public static string Version => Metadata.Version;

    public static string ArchiveSha256 => Metadata.ArchiveSha256;

    // Matches DefaultRawConfig.GlobalUA in Mihomo config/config.go.
    public static string UserAgent => $"clash.meta/{Version}";

    private static MihomoReleaseMetadata ReadMetadata()
    {
        using Stream stream = typeof(BundledMihomo).Assembly.GetManifestResourceStream("ClashTray.MihomoRelease.json")
            ?? throw new InvalidOperationException("Missing bundled Mihomo release metadata.");
        using JsonDocument document = JsonDocument.Parse(stream);
        string version = document.RootElement.GetProperty("version").GetString()
            ?? throw new InvalidOperationException("Missing bundled Mihomo version.");
        string archiveSha256 = document.RootElement.GetProperty("windowsAmd64Sha256").GetString()
            ?? throw new InvalidOperationException("Missing bundled Mihomo archive checksum.");
        return new(version, archiveSha256);
    }

    private sealed record MihomoReleaseMetadata(string Version, string ArchiveSha256);
}
