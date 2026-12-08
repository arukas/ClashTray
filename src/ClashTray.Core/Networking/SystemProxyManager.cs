using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClashTray.Contracts;
using Microsoft.Win32.SafeHandles;

namespace ClashTray.Core;

public sealed class SystemProxyManager : ISystemProxyController
{
    private readonly AppPaths _paths;
    private readonly ISystemProxyRegistry _registry;
    private readonly SystemProxyTransactionJournalStore _transactionStore;
    private readonly Action _notifySystemProxyChanged;

    public SystemProxyManager(AppPaths paths)
        : this(paths, WindowsSystemProxyRegistry.ForCurrentUser(), InternetSettingsNotifier.Notify)
    {
    }

    internal SystemProxyManager(AppPaths paths, ISystemProxyRegistry registry, Action? notifySystemProxyChanged = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _transactionStore = new SystemProxyTransactionJournalStore(paths);
        _notifySystemProxyChanged = notifySystemProxyChanged ?? InternetSettingsNotifier.Notify;
        _paths.EnsureDirectories();
    }

    public SystemProxyState State { get; private set; } = SystemProxyState.Off;

    public static bool IsEnabled => ReadCurrentState().ProxyEnable == 1;

    public SystemProxyState DetectState()
    {
        try
        {
            SystemProxyTransitionJournal? transaction = _transactionStore.Load();
            ProxyOwnershipState? ownership = SystemProxyEvidence.Read<ProxyOwnershipState>(_paths.ProxyOwnershipFile);
            if (transaction is not null && transaction.Stage != SystemProxyTransitionStage.Committed)
            {
                State = SystemProxyState.RestoreRequired;
            }
            else if (ownership is not null && SystemProxyOwnershipPolicy.IsOwnedByClashTray(_registry.ReadCurrentState(), ownership))
            {
                State = SystemProxyState.On;
            }
            else
            {
                State = ownership is not null || SystemProxyEvidence.Exists(_paths.ProxyBackupFile)
                    ? SystemProxyState.RestoreRequired : SystemProxyState.Off;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            State = SystemProxyState.RestoreRequired;
        }
        return State;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Registry writes are journaled before mutation; a failed write is reconciled only when current values still match this transaction.")]
    public async Task EnableAsync(int port, string bypassList, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentNullException.ThrowIfNull(bypassList);
        using SafeFileHandle operation = await ProxyRecoveryDirectory.LockOperationAsync(_paths, cancellationToken).ConfigureAwait(false);
        State = SystemProxyState.Enabling;
        ProxyOwnershipState? previousOwnership = null;
        bool transactionStarted = false;
        try
        {
            SystemProxyTransitionJournal? pendingTransaction =
                await _transactionStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (pendingTransaction is not null)
            {
                if (pendingTransaction.Stage == SystemProxyTransitionStage.Committed)
                {
                    await _transactionStore.ClearAsync().ConfigureAwait(false);
                }
                else
                {
                    State = SystemProxyState.RestoreRequired;
                    throw new InvalidOperationException("系统代理有待恢复的中断操作，请先禁用并恢复原设置。");
                }
            }

            ProxyRegistryState previousState = _registry.ReadCurrentState();
            previousOwnership = await SystemProxyEvidence.ReadAsync<ProxyOwnershipState>(_paths.ProxyOwnershipFile, cancellationToken)
                .ConfigureAwait(false);
            if (previousOwnership is not null
                && !SystemProxyOwnershipPolicy.IsOwnedByClashTray(previousState, previousOwnership))
            {
                State = SystemProxyState.RestoreRequired;
                throw new InvalidOperationException("系统代理已被其他程序修改，请先确认并恢复原设置。");
            }

            if (previousOwnership is null && SystemProxyEvidence.Exists(_paths.ProxyBackupFile))
            {
                State = SystemProxyState.RestoreRequired;
                throw new InvalidOperationException("系统代理存在待恢复的原始设置，请先完成恢复后再启用。");
            }

            if (previousOwnership is not null)
            {
                ProxyRegistryState? backup = await SystemProxyEvidence.ReadAsync<ProxyRegistryState>(_paths.ProxyBackupFile, cancellationToken)
                    .ConfigureAwait(false);
                if (backup is null)
                {
                    State = SystemProxyState.RestoreRequired;
                    throw new InvalidOperationException("原始系统代理备份缺失，请先完成恢复。");
                }
                backup.ValidateNativeValues();
            }
            bool createBackup = previousOwnership is null;
            ProxyRegistryState intendedState = previousState.WithEndpoint(1, $"127.0.0.1:{port}", bypassList);
            SystemProxyTransitionJournal journal = SystemProxyTransitionJournal.Create(
                previousState, intendedState, previousOwnership, createBackup);

            await _transactionStore.SaveAsync(journal, cancellationToken).ConfigureAwait(false);
            transactionStarted = true;
            if (createBackup)
            {
                await SystemProxyEvidence.WriteAsync(_paths.ProxyBackupFile, previousState, cancellationToken)
                    .ConfigureAwait(false);
            }
            await SystemProxyEvidence.WriteAsync(
                    _paths.ProxyOwnershipFile,
                    SystemProxyOwnershipPolicy.Create(intendedState),
                    cancellationToken)
                .ConfigureAwait(false);

            journal = journal with
            {
                Stage = SystemProxyTransitionStage.Applying,
                LastWriteStarted = SystemProxyRegistryField.ProxyEnable
            };
            await _transactionStore.SaveAsync(journal, cancellationToken).ConfigureAwait(false);
            VerifyExpectedState(previousState);
            _registry.SetProxyEnable(intendedState.ProxyEnable);

            journal = journal with { LastWriteStarted = SystemProxyRegistryField.ProxyServer };
            await _transactionStore.SaveAsync(journal, cancellationToken).ConfigureAwait(false);
            ProxyRegistryState expected = previousState with { ProxyEnable = 1, NativeProxyEnable = null };
            VerifyExpectedState(expected);
            _registry.SetProxyServer(intendedState.ProxyServer);

            journal = journal with { LastWriteStarted = SystemProxyRegistryField.ProxyOverride };
            await _transactionStore.SaveAsync(journal, cancellationToken).ConfigureAwait(false);
            expected = expected with { ProxyServer = intendedState.ProxyServer, NativeProxyServer = null };
            VerifyExpectedState(expected);
            _registry.SetProxyOverride(intendedState.ProxyOverride);

            VerifyExpectedState(intendedState);

            journal = journal with { Stage = SystemProxyTransitionStage.Committed };
            await _transactionStore.SaveAsync(journal, CancellationToken.None).ConfigureAwait(false);
            transactionStarted = false;
            State = SystemProxyState.On;
            await _transactionStore.ClearAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            if (!transactionStarted && failure is InvalidDataException or JsonException) { State = SystemProxyState.RestoreRequired; }
            if (transactionStarted)
            {
                try
                {
                    SystemProxyTransactionRecoveryResult recovery =
                        await SystemProxyTransactionRecovery.RecoverAsync(
                                _paths,
                                _registry,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                    if (recovery == SystemProxyTransactionRecoveryResult.Conflict)
                    {
                        State = SystemProxyState.RestoreRequired;
                    }
                    else if (recovery == SystemProxyTransactionRecoveryResult.Restored)
                    {
                        _notifySystemProxyChanged();
                    }
                }
                catch
                {
                    State = SystemProxyState.RestoreRequired;
                }
            }

            if (State is not (SystemProxyState.RestoreRequired or SystemProxyState.On))
            {
                State = previousOwnership is null
                    ? SystemProxyState.Failed
                    : DetectState();
            }

            throw;
        }
        _notifySystemProxyChanged();
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed registry restoration leaves the saved transaction and exposes RestoreRequired for a later retry.")]
    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        State = SystemProxyState.Disabling;
        try
        {
            SystemProxyRecoveryOutcome outcome = await SystemProxyRecovery.RestoreProfileAsync(
                _paths, _registry, allowOwnershipOnly: true, cancellationToken).ConfigureAwait(false);
            if (outcome is SystemProxyRecoveryOutcome.Conflict or SystemProxyRecoveryOutcome.Failed)
            {
                State = SystemProxyState.RestoreRequired;
                return;
            }
            State = SystemProxyState.Off;
        }
        catch
        {
            State = SystemProxyState.RestoreRequired;
            throw;
        }
        _notifySystemProxyChanged();
    }

    private void VerifyExpectedState(ProxyRegistryState expected)
    {
        if (_registry.ReadCurrentState() != expected)
        {
            throw new IOException("Windows 系统代理设置与本次操作预期不符。");
        }
    }

    public static ProxyRegistryState ReadCurrentState() =>
        WindowsSystemProxyRegistry.ForCurrentUser().ReadCurrentState();

}

public sealed record ProxyRegistryState(
    [property: JsonRequired] int ProxyEnable,
    string? ProxyServer,
    string? ProxyOverride,
    string? AutoConfigUrl,
    [property: JsonRequired] int AutoDetect)
{
    public bool HasNativeSnapshot { get; init; }

    internal ProxyRegistryState AsRecordedBy(ProxyRegistryState expected) =>
        !expected.HasNativeSnapshot && HasNativeSnapshot ? AsLegacySnapshot() : this;

    internal ProxyRegistryState AsLegacySnapshot() => !HasNativeSnapshot ? this : new(
        ProxyEnable, LegacyString(ProxyServer, NativeProxyServer), LegacyString(ProxyOverride, NativeProxyOverride),
        LegacyString(AutoConfigUrl, NativeAutoConfigUrl), AutoDetect);

    private static string? LegacyString(string? value, ProxyRegistryValue? native) =>
        value is not null && native?.Kind == Microsoft.Win32.RegistryValueKind.ExpandString
            ? Environment.ExpandEnvironmentVariables(value) : value;

    public ProxyRegistryValue? NativeProxyEnable { get; init; }
    public ProxyRegistryValue? NativeProxyServer { get; init; }
    public ProxyRegistryValue? NativeProxyOverride { get; init; }
    public ProxyRegistryValue? NativeAutoConfigUrl { get; init; }
    public ProxyRegistryValue? NativeAutoDetect { get; init; }

    internal void ValidateNativeValues()
    {
        if ((NativeProxyEnable is not null && !MatchesNumber(NativeProxyEnable, ProxyEnable))
            || (NativeAutoDetect is not null && !MatchesNumber(NativeAutoDetect, AutoDetect))
            || (NativeProxyServer is not null && NativeProxyServer.Decode() as string != ProxyServer)
            || (NativeProxyOverride is not null && NativeProxyOverride.Decode() as string != ProxyOverride)
            || (NativeAutoConfigUrl is not null && NativeAutoConfigUrl.Decode() as string != AutoConfigUrl))
        {
            throw new InvalidDataException("系统代理恢复记录中的注册表类型与值不一致。");
        }
    }

    private static bool MatchesNumber(ProxyRegistryValue native, int logical) =>
        (native.Decode() is int value ? value : 0) == logical;

    internal ProxyRegistryState WithEndpoint(int enabled, string? server, string? bypass) => this with
    {
        ProxyEnable = enabled, ProxyServer = server, ProxyOverride = bypass,
        NativeProxyEnable = null, NativeProxyServer = null, NativeProxyOverride = null
    };
}

internal static class InternetSettingsNotifier
{
    private const int InternetOptionSettingsChanged = 39;
    private const int InternetOptionRefresh = 37;

    public static void Notify()
    {
        bool changed = InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
        int changeError = changed ? 0 : System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
        bool refreshed = InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        if (!changed || !refreshed)
        {
            int error = changed ? System.Runtime.InteropServices.Marshal.GetLastPInvokeError() : changeError;
            throw new IOException("系统代理设置已写入，但 Windows 未确认刷新。",
                new System.ComponentModel.Win32Exception(error));
        }
    }

    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);
}
