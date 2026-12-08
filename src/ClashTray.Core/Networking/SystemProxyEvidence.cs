using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace ClashTray.Core;

internal static class SystemProxyEvidence
{
    // Recovery runs during startup and uninstall. Apply the same limit before publishing a record and when reading it.
    private const long MaxBytes = 32L * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static T? Read<T>(string path) where T : class
    {
        using FileStream? stream = Open(path, asynchronous: false);
        if (stream is null) { return null; }
        CheckLength(stream);
        return JsonSerializer.Deserialize<T>(stream, Options)
            ?? throw new JsonException("系统代理恢复记录为空。");
    }

    internal static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using FileStream? stream = Open(path, asynchronous: true);
        if (stream is null) { return null; }
        CheckLength(stream);
        return await JsonSerializer.DeserializeAsync<T>(stream, Options, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("系统代理恢复记录为空。");
    }

    internal static Task WriteAsync<T>(string path, T record, CancellationToken cancellationToken) =>
        AtomicFile.WriteJsonAsync(path, record, Options, MaxBytes, cancellationToken);

    private static FileStream? Open(string path, bool asynchronous)
    {
        SafeFileHandle? handle = null;
        try
        {
            handle = ProxyRecoveryDirectory.OpenRecord(path, asynchronous);
            if (handle is null) { return null; }
            if ((File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw new InvalidDataException("系统代理恢复记录必须是普通文件。");
            }
            FileStream stream = new(handle, FileAccess.Read, 4096, asynchronous);
            handle = null; // The stream now owns the native handle.
            return stream;
        }
        finally { handle?.Dispose(); }
    }

    private static void CheckLength(FileStream stream)
    {
        if (stream.Length > MaxBytes) { throw new InvalidDataException("系统代理恢复记录超出大小限制。"); }
    }
}
