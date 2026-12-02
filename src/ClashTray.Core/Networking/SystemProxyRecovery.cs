using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace ClashTray.Core;

public enum SystemProxyRecoveryOutcome
{
    NothingToRestore,
    Restored,
    Conflict,
    Failed
}

/// <summary>
/// Aggregated result for the uninstall-time proxy recovery probe. Conflict
/// means another application now owns the registry values, so ClashTray must
/// not overwrite them; Failed means ClashTray-owned recovery evidence remains
/// and the caller should keep the files/records for a retry.
/// </summary>
public sealed record SystemProxyRecoveryResult(
    SystemProxyRecoveryOutcome Outcome,
    int RestoredProfiles = 0,
    int ConflictProfiles = 0,
    int FailedProfiles = 0,
    string? Error = null)
{
    public int ExitCode => Outcome switch
    {
        SystemProxyRecoveryOutcome.Failed => 1,
        SystemProxyRecoveryOutcome.Conflict => 2,
        _ => 0
    };
}

/// <summary>
/// Best-effort recovery used by the packaged service when the desktop process is
/// no longer available to run its normal per-user cleanup path.
/// </summary>
public static class SystemProxyRecovery
{
    private const string InternetSettingsPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings";
    private const string ProfileListPath = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList";
    private readonly static JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static SystemProxyRecoveryResult RestoreOwnedStatesForLoadedUsers()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new(SystemProxyRecoveryOutcome.NothingToRestore);
        }

        using RegistryKey? profiles = Registry.LocalMachine.OpenSubKey(ProfileListPath, writable: false);
        if (profiles is null)
        {
            return new(
                SystemProxyRecoveryOutcome.Failed,
                Error: "无法读取 Windows 用户配置列表，不能确认系统代理恢复状态。");
        }

        int restored = 0;
        int conflicts = 0;
        int failed = 0;
        string? lastError = null;
        HashSet<string> loadedUserSids = Registry.Users.GetSubKeyNames()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string sid in profiles.GetSubKeyNames())
        {
            if (!loadedUserSids.Contains(sid))
            {
                // Offline profiles have no loaded HKU hive, so their Windows
                // proxy values cannot be changed from this process. Leave their
                // recovery records untouched instead of failing the uninstall.
                continue;
            }

            try
            {
                using RegistryKey? profile = profiles.OpenSubKey(sid, writable: false);
                string? profilePath = profile?.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrWhiteSpace(profilePath))
                {
                    continue;
                }

                profilePath = Environment.ExpandEnvironmentVariables(profilePath);
                string localRoot = Path.Combine(profilePath, "AppData", "Local", "ClashTray");
                AppPaths paths = new(localRoot, localRoot);
                bool hasRecoveryEvidence = File.Exists(paths.ProxyBackupFile)
                    || File.Exists(paths.ProxyOwnershipFile)
                    || File.Exists(paths.ProxyTransactionFile);

                using RegistryKey? internetSettings =
                    Registry.Users.OpenSubKey($"{sid}\\{InternetSettingsPath}", writable: true);
                if (internetSettings is null)
                {
                    if (hasRecoveryEvidence)
                    {
                        failed++;
                        lastError = "无法打开用户的 Windows 代理设置，恢复记录已保留。";
                    }

                    continue;
                }

                SystemProxyRecoveryOutcome outcome = RestoreProfile(
                    paths,
                    WindowsSystemProxyRegistry.ForUser(sid));
                switch (outcome)
                {
                    case SystemProxyRecoveryOutcome.Restored:
                        restored++;
                        break;
                    case SystemProxyRecoveryOutcome.Conflict:
                        conflicts++;
                        break;
                    case SystemProxyRecoveryOutcome.Failed:
                        failed++;
                        lastError = "系统代理恢复失败，恢复记录已保留，可重试。";
                        break;
                }
            }
            catch (Exception exception) when (
                exception is IOException
                or InvalidDataException
                or UnauthorizedAccessException
                or JsonException
                or System.Security.SecurityException)
            {
                failed++;
                lastError = ErrorSanitizer.Sanitize(exception);
            }
        }

        if (failed > 0)
        {
            return new(
                SystemProxyRecoveryOutcome.Failed,
                restored,
                conflicts,
                failed,
                lastError);
        }

        if (restored > 0)
        {
            NotifyAllUsers();
            return new(SystemProxyRecoveryOutcome.Restored, restored, conflicts, 0);
        }

        return conflicts > 0
            ? new(SystemProxyRecoveryOutcome.Conflict, 0, conflicts, 0)
            : new(SystemProxyRecoveryOutcome.NothingToRestore);
    }

    /// <summary>
    /// Restores one user's owned proxy state. Recovery evidence is deleted only
    /// after the registry write and read-back both succeed.
    /// </summary>
    internal static SystemProxyRecoveryOutcome RestoreProfile(
        AppPaths paths,
        ISystemProxyRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(registry);

        SystemProxyTransactionRecoveryResult transactionResult =
            SystemProxyTransactionRecovery.RecoverAsync(paths, registry)
                .GetAwaiter()
                .GetResult();
        if (transactionResult == SystemProxyTransactionRecoveryResult.Restored)
        {
            return SystemProxyRecoveryOutcome.Restored;
        }

        if (transactionResult == SystemProxyTransactionRecoveryResult.Conflict)
        {
            return SystemProxyRecoveryOutcome.Conflict;
        }

        bool hasBackup = File.Exists(paths.ProxyBackupFile);
        bool hasOwnership = File.Exists(paths.ProxyOwnershipFile);
        if (!hasBackup && !hasOwnership)
        {
            return SystemProxyRecoveryOutcome.NothingToRestore;
        }

        if (hasBackup != hasOwnership)
        {
            return SystemProxyRecoveryOutcome.Failed;
        }

        ProxyRegistryState? backup =
            JsonSerializer.Deserialize<ProxyRegistryState>(File.ReadAllText(paths.ProxyBackupFile), JsonOptions);
        ProxyOwnershipState? ownership =
            JsonSerializer.Deserialize<ProxyOwnershipState>(File.ReadAllText(paths.ProxyOwnershipFile), JsonOptions);
        if (backup is null || ownership is null)
        {
            return SystemProxyRecoveryOutcome.Failed;
        }

        ProxyRegistryState current = registry.ReadCurrentState();
        if (!SystemProxyOwnershipPolicy.CanRestore(current, backup, ownership))
        {
            return SystemProxyRecoveryOutcome.Conflict;
        }

        registry.WriteState(backup);
        if (registry.ReadCurrentState() != backup)
        {
            return SystemProxyRecoveryOutcome.Failed;
        }

        File.Delete(paths.ProxyBackupFile);
        File.Delete(paths.ProxyOwnershipFile);
        if (File.Exists(paths.ProxyTransactionFile))
        {
            File.Delete(paths.ProxyTransactionFile);
        }

        return SystemProxyRecoveryOutcome.Restored;
    }

    private static void NotifyAllUsers()
    {
        _ = SendMessageTimeout(
            new IntPtr(-1),
            0x001A,
            IntPtr.Zero,
            IntPtr.Zero,
            0x0002,
            2000,
            out _);
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr windowHandle,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        uint flags,
        uint timeout,
        out IntPtr result);
}
