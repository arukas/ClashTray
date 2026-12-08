using System.Buffers.Binary;
using System.Text.Json;

namespace ClashTray.Core;

public sealed record ManagedCoreMetadata(
    string Version,
    Uri DownloadUri,
    string ArchiveSha256,
    string ExecutableSha256);

public static class ManagedCoreVerifier
{
    private const int MaxMetadataBytes = 16 * 1024;
    private const long MaxExecutableBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task ValidateAsync(
        AppPaths paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ThrowIfChangePending(paths);
        await ValidateFilesAsync(
            paths,
            paths.ManagedCoreExecutable,
            paths.ManagedCoreMetadata,
            requireExactManagedPaths: true,
            cancellationToken).ConfigureAwait(false);
        ThrowIfChangePending(paths);
    }

    private static void ThrowIfChangePending(AppPaths paths)
    {
        if (CoreUpdateTransaction.IsPending(paths))
        {
            throw new InvalidDataException("受管 Mihomo 核心更新尚未完成。");
        }
    }

    internal static async Task ValidateFilesAsync(
        AppPaths paths,
        string executablePath,
        string metadataPath,
        bool requireExactManagedPaths = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!IsCoreArtifactPath(paths, executablePath)
            || (requireExactManagedPaths
                && !string.Equals(
                    Path.GetFullPath(executablePath),
                    Path.GetFullPath(paths.ManagedCoreExecutable),
                    StringComparison.OrdinalIgnoreCase))
            || !File.Exists(executablePath))
        {
            throw new InvalidDataException("受管 Mihomo 核心路径不存在或包含不受信任的重解析点。");
        }

        if (!IsCoreArtifactPath(paths, metadataPath)
            || (requireExactManagedPaths
                && !string.Equals(
                    Path.GetFullPath(metadataPath),
                    Path.GetFullPath(paths.ManagedCoreMetadata),
                    StringComparison.OrdinalIgnoreCase))
            || !File.Exists(metadataPath)
            || File.GetAttributes(metadataPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidDataException("受管 Mihomo 核心缺少可信安装清单。");
        }

        // Keep the executable open while reading its manifest so a writer cannot swap generations between checks.
        await using FileStream executable = File.OpenRead(executablePath);
        ManagedCoreMetadata metadata;
        try
        {
            await using FileStream stream = OpenManifest(metadataPath);
            metadata = await JsonSerializer.DeserializeAsync<ManagedCoreMetadata>(stream, JsonOptions, cancellationToken)
                ?? throw new InvalidDataException("受管 Mihomo 核心安装清单为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("受管 Mihomo 核心安装清单无效。", exception);
        }

        try
        {
            CoreUpdater.ValidateManifest(new CoreUpdateManifest(metadata.Version, metadata.DownloadUri, metadata.ArchiveSha256));
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("受管 Mihomo 核心安装清单的来源未经批准。", exception);
        }

        ValidateWindowsAmd64Executable(executable);
    }

    public static void ValidateWindowsAmd64Executable(string path)
    {
        using FileStream stream = File.OpenRead(path);
        ValidateWindowsAmd64Executable(stream);
    }

    private static void ValidateWindowsAmd64Executable(FileStream stream)
    {
        if (stream.Length < 0x40)
        {
            throw new InvalidDataException("Mihomo 核心过小，不是有效的 Windows PE 文件。");
        }

        if (stream.Length > MaxExecutableBytes)
        {
            throw new InvalidDataException("Mihomo 核心超过允许的大小限制。");
        }

        Span<byte> dosHeader = stackalloc byte[0x40];
        stream.ReadExactly(dosHeader);
        if (dosHeader[0] != (byte)'M' || dosHeader[1] != (byte)'Z')
        {
            throw new InvalidDataException("Mihomo 核心不是 Windows 可执行文件。");
        }

        int peHeaderOffset = BinaryPrimitives.ReadInt32LittleEndian(dosHeader[0x3C..]);
        const int coffSize = 24;
        if (peHeaderOffset < dosHeader.Length || peHeaderOffset > stream.Length - coffSize)
        {
            throw new InvalidDataException("Mihomo 核心的 PE 头无效。");
        }

        stream.Position = peHeaderOffset;
        Span<byte> coff = stackalloc byte[coffSize];
        stream.ReadExactly(coff);
        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(coff[6..]);
        int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(coff[20..]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(coff[22..]);
        const int sectionSize = 40;
        const int optionalPrefixSize = 112;
        long sectionTable = stream.Position + optionalSize;
        long headersEnd = sectionTable + sectionCount * sectionSize;
        if (BinaryPrimitives.ReadUInt32LittleEndian(coff) != 0x4550
            || BinaryPrimitives.ReadUInt16LittleEndian(coff[4..]) != 0x8664
            || (flags & 0x2002) != 0x0002 // IMAGE_FILE_EXECUTABLE_IMAGE, without IMAGE_FILE_DLL
            || sectionCount is < 1 or > 96 || optionalSize < optionalPrefixSize || headersEnd > stream.Length)
        {
            throw new InvalidDataException("Mihomo 核心缺少有效的 Windows x64 可执行映像头。");
        }

        Span<byte> optional = stackalloc byte[optionalPrefixSize];
        stream.ReadExactly(optional);
        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(optional[16..]);
        uint headersSize = BinaryPrimitives.ReadUInt32LittleEndian(optional[60..]);
        if (BinaryPrimitives.ReadUInt16LittleEndian(optional) != 0x20b || entry == 0
            || headersSize < headersEnd || headersSize > stream.Length)
        {
            throw new InvalidDataException("Mihomo 核心的 PE32+ 头无效。");
        }

        stream.Position = sectionTable;
        Span<byte> section = stackalloc byte[sectionSize];
        bool hasEntryPoint = false;
        for (int i = 0; i < sectionCount; i++)
        {
            stream.ReadExactly(section);
            uint address = BinaryPrimitives.ReadUInt32LittleEndian(section[12..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(section[16..]);
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(section[20..]);
            uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(section[36..]);
            if (size == 0) { continue; }
            if (offset < headersSize || (long)offset + size > stream.Length)
            {
                throw new InvalidDataException("Mihomo 核心的 PE 节超出文件范围。");
            }
            hasEntryPoint |= (attributes & 0x20000000) != 0 && entry >= address && entry - address < size;
        }
        if (!hasEntryPoint)
        {
            throw new InvalidDataException("Mihomo 核心缺少可执行入口。");
        }
    }

    private static FileStream OpenManifest(string path)
    {
        FileStream stream = File.OpenRead(path);
        if (stream.Length <= MaxMetadataBytes) { return stream; }
        stream.Dispose();
        throw new InvalidDataException("受管 Mihomo 核心安装清单过大。");
    }

    public static string? TryReadInstalledVersion(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        try
        {
            string metadataPath = paths.ManagedCoreMetadata;
            if (CoreUpdateTransaction.IsPending(paths) || !IsCoreArtifactPath(paths, metadataPath) || !File.Exists(metadataPath))
            {
                return null;
            }

            using FileStream stream = OpenManifest(metadataPath);
            ManagedCoreMetadata? metadata = JsonSerializer.Deserialize<ManagedCoreMetadata>(stream, JsonOptions);
            return string.IsNullOrWhiteSpace(metadata?.Version) || CoreUpdateTransaction.IsPending(paths) ? null : metadata.Version;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsCoreArtifactPath(AppPaths paths, string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            return directory is not null
                && string.Equals(
                    directory,
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.CoreRoot)),
                    StringComparison.OrdinalIgnoreCase)
                && !CorePathPolicy.HasReparsePointOnPath(fullPath, paths.ProgramRoot);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
