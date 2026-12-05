namespace ClashTray.Core;

public static class CoreUpdatePresets
{
    public static string PinnedVersion => BundledMihomo.Version;

    public static string PinnedSha256 => BundledMihomo.ArchiveSha256;

    public static Uri BuildOfficialDownloadUri(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        Uri uri = new(
            $"https://github.com/MetaCubeX/mihomo/releases/download/{version}/mihomo-windows-amd64-{version}.zip",
            UriKind.Absolute);
        CoreUpdater.ValidateManifest(new CoreUpdateManifest(version, uri, string.Empty));
        return uri;
    }
}
