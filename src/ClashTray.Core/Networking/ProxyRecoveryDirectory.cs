using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ClashTray.Core;

// Uninstall runs elevated and the per-user records may be under user-writable directories.
// Hold the directory chain stable while the normal per-user transaction is replayed.
internal sealed class ProxyRecoveryDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _directories = [];

    internal static ProxyRecoveryDirectory? TryOpen(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!Path.IsPathFullyQualified(path) || fullPath.Length < 3 || !char.IsAsciiLetter(fullPath[0])
            || fullPath[1] != ':' || fullPath[2] != Path.DirectorySeparatorChar)
        {
            throw new InvalidDataException("卸载时只能恢复本机用户目录中的系统代理记录。");
        }

        Stack<string> ancestors = new();
        for (DirectoryInfo? directory = new(fullPath); directory is not null; directory = directory.Parent)
        {
            ancestors.Push(directory.FullName);
        }

        ProxyRecoveryDirectory? lease = new();
        try
        {
            foreach (string ancestor in ancestors)
            {
                const uint readAttributes = 0x80, backupSemantics = 0x02000000;
                SafeFileHandle? handle = null;
                try
                {
                    handle = OpenHandle(ancestor, readAttributes, FileShare.Read, backupSemantics);
                    if (handle is null) { return null; }
                    FileAttributes flags = File.GetAttributes(handle);
                    if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    {
                        throw new InvalidDataException("系统代理恢复目录包含重解析点或不是目录。");
                    }
                    lease._directories.Add(handle);
                    handle = null;
                }
                finally { handle?.Dispose(); }
            }
            ProxyRecoveryDirectory result = lease;
            lease = null;
            return result;
        }
        finally { lease?.Dispose(); }
    }

    // An exclusive, delete-on-close handle also releases the operation after an abrupt process exit.
    // Both desktop and uninstall use this fixed entry. Never follow a replacement at its name.
    internal static async Task<SafeFileHandle> LockOperationAsync(AppPaths paths, CancellationToken cancellationToken)
    {
        const uint readAndDelete = 0x80010000, openAlways = 4;
        const uint openReparsePoint = 0x00200000, deleteOnClose = 0x04000000;
        string path = Path.Combine(paths.LocalRoot, "system-proxy-operation.lock");
        long started = Stopwatch.GetTimestamp();
        for (int delayMs = 5; ; delayMs = Math.Min(100, delayMs * 2))
        {
            cancellationToken.ThrowIfCancellationRequested();
            SafeFileHandle handle = CreateFile(path, readAndDelete, FileShare.None, IntPtr.Zero,
                openAlways, openReparsePoint | deleteOnClose, IntPtr.Zero);
            if (!handle.IsInvalid) { return handle; }
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is not (5 or 32 or 33) || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
            {
                throw new IOException("无法取得系统代理操作的独占访问权。", new Win32Exception(error));
            }
            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static SafeFileHandle? OpenRecord(string path, bool asynchronous)
    {
        const uint genericRead = 0x80000000, overlapped = 0x40000000;
        return OpenHandle(path, genericRead, FileShare.Read | FileShare.Delete, asynchronous ? overlapped : 0);
    }

    private static SafeFileHandle? OpenHandle(string path, uint access, FileShare share, uint flags)
    {
        const uint openExisting = 3, openReparsePoint = 0x00200000;
        SafeFileHandle handle = CreateFile(path, access, share, IntPtr.Zero, openExisting, flags | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) { return handle; }
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error is 2 or 3) { return null; }
        throw new IOException("无法打开系统代理恢复记录或其所在目录。", new Win32Exception(error));
    }

    public void Dispose()
    {
        for (int i = _directories.Count - 1; i >= 0; i--) { _directories[i].Dispose(); }
        _directories.Clear();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint creationDisposition, uint flags, IntPtr template);
}
