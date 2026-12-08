using System.Text.Json;

namespace ClashTray.Core;

internal static class AtomicFile
{
    public static async Task WriteBytesAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        string temporaryPath = CreateTemporaryPath(path);
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, content, cancellationToken);
            await ReplaceAsync(temporaryPath, path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteTemporaryFile(temporaryPath);
        }
    }

    public static Task WriteJsonAsync<T>(
        string path,
        T value,
        JsonSerializerOptions options,
        CancellationToken cancellationToken = default) =>
        WriteJsonAsync(path, value, options, long.MaxValue, cancellationToken);

    internal static async Task WriteJsonAsync<T>(
        string path, T value, JsonSerializerOptions options, long maxBytes, CancellationToken cancellationToken)
    {
        string temporaryPath = CreateTemporaryPath(path);
        try
        {
            await using (FileStream stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, value, options, cancellationToken);
                if (stream.Length > maxBytes) { throw new InvalidDataException("JSON record exceeds its size limit."); }
                await stream.FlushAsync(cancellationToken);
            }

            await ReplaceAsync(temporaryPath, path, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteTemporaryFile(temporaryPath);
        }
    }

    internal static Task ReplaceAsync(string temporaryPath, string destinationPath, CancellationToken cancellationToken) =>
        RetryFileChangeAsync(() => File.Move(temporaryPath, destinationPath, overwrite: true), cancellationToken);

    internal static async Task<bool> MoveIfPresentAsync(string source, string destination, CancellationToken cancellationToken)
    {
        try
        {
            await RetryFileChangeAsync(() => File.Move(source, destination), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    internal static async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        try { await RetryFileChangeAsync(() => File.Delete(path), cancellationToken).ConfigureAwait(false); }
        catch (DirectoryNotFoundException) { /* The destination is already absent. */ }
    }

    internal static Task DeleteEmptyDirectoryAsync(string path, CancellationToken cancellationToken) =>
        RetryFileChangeAsync(() => Directory.Delete(path), cancellationToken);

    // Windows may report ACCESS_DENIED as well as a sharing violation when another handle
    // briefly denies deletion. A directory can also report DIR_NOT_EMPTY after its last child was moved.
    private static async Task RetryFileChangeAsync(Action change, CancellationToken cancellationToken)
    {
        for (int delayMs = 5; ; delayMs *= 2)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                change();
                return;
            }
            catch (Exception error) when (delayMs <= 160
                && error is IOException or UnauthorizedAccessException
                && (error.HResult & 0xffff) is 5 or 32 or 33 or 145)
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static string CreateTemporaryPath(string path) =>
        $"{path}.{Guid.NewGuid():N}.tmp";

    private static void DeleteTemporaryFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
