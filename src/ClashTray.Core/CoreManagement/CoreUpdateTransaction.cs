namespace ClashTray.Core;

// Only these four service-owned files participate. An atomic directory rename commits
// the whole change. Until then, each replace keeps the original beside its undo marker.
internal sealed class CoreUpdateTransaction : IAsyncDisposable
{
    private readonly string[] _targets;
    private readonly string _pending;
    private readonly string _finished;
    private readonly FileStream _lease;
    internal string StagingDirectory { get; }

    private CoreUpdateTransaction(AppPaths paths, FileStream lease)
    {
        _targets = [paths.ManagedCoreExecutable, paths.ManagedCoreMetadata,
            paths.ManagedCoreExecutable + ".previous", paths.ManagedCoreMetadata + ".previous"];
        _pending = PendingPath(paths);
        _finished = Path.Combine(paths.CoreRoot, "change-finished");
        StagingDirectory = Path.Combine(paths.CoreRoot, "change-stage");
        _lease = lease;
    }

    private static string PendingPath(AppPaths paths) => Path.Combine(paths.CoreRoot, "change-pending");
    internal static bool IsPending(AppPaths paths) => Attributes(PendingPath(paths)) is not null;

    internal static async Task<CoreUpdateTransaction> OpenAsync(AppPaths paths, CancellationToken token)
    {
        if (CorePathPolicy.HasReparsePointOnPath(paths.CoreRoot, paths.ProgramRoot))
        {
            throw new InvalidDataException("受管核心目录包含重解析点。");
        }
        string lockPath = Path.Combine(paths.CoreRoot, "change.lock");
        _ = IsRegularFile(lockPath);
        FileStream lease;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.None);
                break;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33
                && System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(5))
            {
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }

        CoreUpdateTransaction transaction = new(paths, lease);
        try
        {
            await transaction.DeleteFinishedAsync(token).ConfigureAwait(false);
            if (IsPending(paths)) { await transaction.RestoreAsync(token).ConfigureAwait(false); }
            await transaction.DeleteStagingFilesAsync(token).ConfigureAwait(false);
            return transaction;
        }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal static async Task RecoverIfPendingAsync(AppPaths paths, CancellationToken token)
    {
        if (IsPending(paths) || Attributes(Path.Combine(paths.CoreRoot, "change-stage")) is not null
            || Attributes(Path.Combine(paths.CoreRoot, "change-finished")) is not null)
        {
            await using CoreUpdateTransaction transaction = await OpenAsync(paths, token).ConfigureAwait(false);
        }
    }

    internal async Task ApplyAsync(Func<Task> change)
    {
        Directory.CreateDirectory(_pending);
        try
        {
            await change().ConfigureAwait(false);
            Directory.Move(_pending, _finished);
        }
        catch (Exception failure)
        {
            try { await RestoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception restoreFailure) when (restoreFailure is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new IOException("核心更新未完成，恢复证据已保留。", new AggregateException(failure, restoreFailure));
            }
            throw;
        }
        // If an open handle delays garbage collection, the next writer retries.
        try { await DeleteFinishedAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void Replace(string target, string candidate)
    {
        string original = Original(target);
        if (IsRegularFile(target))
        {
            File.Replace(candidate, target, original, ignoreMetadataErrors: true);
        }
        else
        {
            using (File.Open(original + ".absent", FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Move(candidate, target);
        }
    }

    internal void Remove(string target) => File.Move(target, Original(target));

    private string Original(string target)
    {
        if (Array.IndexOf(_targets, target) < 0) { throw new ArgumentException("未知的核心更新文件。", nameof(target)); }
        return Path.Combine(_pending, Path.GetFileName(target));
    }

    private async Task RestoreAsync(CancellationToken token)
    {
        EnsureDirectory(_pending);
        foreach (string target in _targets)
        {
            string original = Original(target);
            if (IsRegularFile(original))
            {
                _ = IsRegularFile(target);
                await AtomicFile.ReplaceAsync(original, target, token).ConfigureAwait(false);
            }
            else if (IsRegularFile(original + ".absent"))
            {
                if (IsRegularFile(target)) { await AtomicFile.DeleteAsync(target, token).ConfigureAwait(false); }
                await AtomicFile.DeleteAsync(original + ".absent", token).ConfigureAwait(false);
            }
        }
        await AtomicFile.DeleteEmptyDirectoryAsync(_pending, token).ConfigureAwait(false);
    }

    private async Task DeleteFinishedAsync(CancellationToken token)
    {
        if (Attributes(_finished) is null) { return; }
        EnsureDirectory(_finished);
        foreach (string target in _targets)
        {
            string original = Path.Combine(_finished, Path.GetFileName(target));
            if (IsRegularFile(original)) { File.Delete(original); }
            if (IsRegularFile(original + ".absent")) { File.Delete(original + ".absent"); }
        }
        await AtomicFile.DeleteEmptyDirectoryAsync(_finished, token).ConfigureAwait(false);
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool IsRegularFile(string path)
    {
        FileAttributes? attributes = Attributes(path);
        if (attributes is null) { return false; }
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("核心更新记录不是普通文件。");
        }
        return true;
    }

    private static void EnsureDirectory(string path)
    {
        if ((Attributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new InvalidDataException("核心更新记录目录无效。");
        }
    }

    private async Task DeleteStagingFilesAsync(CancellationToken token)
    {
        if (Attributes(StagingDirectory) is null) { return; }
        EnsureDirectory(StagingDirectory);
        foreach (string name in new[] { "mihomo.zip", "mihomo.exe", "manifest.json", "previous.exe", "previous.json" })
        {
            string file = Path.Combine(StagingDirectory, name);
            if (IsRegularFile(file)) { File.Delete(file); }
        }
        await AtomicFile.DeleteEmptyDirectoryAsync(StagingDirectory, token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        // A sharing violation after a completed change leaves only named scratch files.
        // The next owner retries before reusing the directory.
        try { await DeleteStagingFilesAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally { await _lease.DisposeAsync().ConfigureAwait(false); }
    }
}
