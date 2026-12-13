using System.Text.Json.Serialization;

namespace ClashTray.Core;

internal enum SystemProxyTransitionStage
{
    Prepared,
    Applying,
    Restoring,
    Committed,
    Releasing,
    Released,
    RolledBack
}

internal enum SystemProxyRegistryField
{
    None,
    ProxyEnable,
    ProxyServer,
    ProxyOverride
}

internal sealed record SystemProxyTransitionJournal(
    Guid OperationId,
    [property: JsonRequired] SystemProxyTransitionStage Stage,
    [property: JsonRequired] SystemProxyRegistryField LastWriteStarted,
    ProxyRegistryState PreviousState,
    ProxyRegistryState IntendedState,
    ProxyOwnershipState? PreviousOwnership,
    [property: JsonRequired] bool CreatedBackup)
{
    public int Version { get; init; } = 1;

    public static SystemProxyTransitionJournal Create(
        ProxyRegistryState previousState,
        ProxyRegistryState intendedState,
        ProxyOwnershipState? previousOwnership,
        bool createdBackup) =>
        new(
            Guid.NewGuid(),
            SystemProxyTransitionStage.Prepared,
            SystemProxyRegistryField.None,
            previousState,
            intendedState,
            previousOwnership,
            createdBackup);

    public void Validate()
    {
        bool releasing = Stage is SystemProxyTransitionStage.Releasing or SystemProxyTransitionStage.Released;
        if (Version != 1 || OperationId == Guid.Empty
            || !Enum.IsDefined(Stage)
            || !Enum.IsDefined(LastWriteStarted)
            || PreviousState is null || IntendedState is null
            || (Stage == SystemProxyTransitionStage.Prepared && LastWriteStarted != SystemProxyRegistryField.None)
            || (Stage == SystemProxyTransitionStage.Committed && LastWriteStarted != SystemProxyRegistryField.ProxyOverride)
            || PreviousOwnership is { IsConsistent: false }
            || (!releasing && (string.IsNullOrWhiteSpace(IntendedState.ProxyServer) || IntendedState.ProxyEnable != 1)))
        {
            throw new InvalidDataException("系统代理恢复事务记录无效。");
        }

        PreviousState.ValidateNativeValues();
        IntendedState.ValidateNativeValues();
        if (releasing && (!CreatedBackup || PreviousOwnership is not null || LastWriteStarted != SystemProxyRegistryField.ProxyOverride))
        {
            throw new InvalidDataException("系统代理释放事务记录无效。");
        }
        if (CreatedBackup && PreviousOwnership is not null)
        {
            throw new InvalidDataException("新建的系统代理备份不能已有 ClashTray 所有权记录。");
        }
    }
}

internal sealed class SystemProxyTransactionJournalStore
{
    private readonly AppPaths _paths;

    public SystemProxyTransactionJournalStore(AppPaths paths)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
    }

    public async Task<SystemProxyTransitionJournal?> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        SystemProxyTransitionJournal? journal = await SystemProxyEvidence
            .ReadAsync<SystemProxyTransitionJournal>(_paths.ProxyTransactionFile, cancellationToken).ConfigureAwait(false);
        journal?.Validate();
        return journal;
    }

    public SystemProxyTransitionJournal? Load()
    {
        SystemProxyTransitionJournal? journal = SystemProxyEvidence.Read<SystemProxyTransitionJournal>(_paths.ProxyTransactionFile);
        journal?.Validate();
        return journal;
    }

    public Task SaveAsync(
        SystemProxyTransitionJournal journal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(journal);
        journal.Validate();
        return SystemProxyEvidence.WriteAsync(_paths.ProxyTransactionFile, journal, cancellationToken);
    }

    public Task ClearAsync() => AtomicFile.DeleteAsync(_paths.ProxyTransactionFile);
}

internal enum SystemProxyTransactionRecoveryResult
{
    None,
    Restored,
    Committed,
    Conflict
}

internal static class SystemProxyTransactionRecovery
{

    public static async Task<SystemProxyTransactionRecoveryResult> RecoverAsync(
        AppPaths paths,
        ISystemProxyRegistry registry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(registry);
        SystemProxyTransactionJournalStore store = new(paths);
        SystemProxyTransitionJournal? journal = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (journal is null)
        {
            return SystemProxyTransactionRecoveryResult.None;
        }

        if (journal.Stage == SystemProxyTransitionStage.Committed)
        {
            await store.ClearAsync().ConfigureAwait(false);
            return SystemProxyTransactionRecoveryResult.Committed;
        }

        if (journal.Stage is not (SystemProxyTransitionStage.Released or SystemProxyTransitionStage.RolledBack))
        {
            ProxyRegistryState current = registry.ReadCurrentState();
            if (!CanRecover(current, journal))
            {
                return SystemProxyTransactionRecoveryResult.Conflict;
            }

            if (journal.Stage != SystemProxyTransitionStage.Releasing)
            {
                await store.SaveAsync(journal with { Stage = SystemProxyTransitionStage.Restoring }, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            if (registry.ReadCurrentState() != current) { return SystemProxyTransactionRecoveryResult.Conflict; }
            if (current.AsRecordedBy(journal.PreviousState) != journal.PreviousState)
            {
                registry.WriteState(journal.PreviousState);
            }
            if (registry.ReadCurrentState().AsRecordedBy(journal.PreviousState) != journal.PreviousState)
            {
                throw new IOException("Windows proxy registry did not match the restored transaction state.");
            }
            SystemProxyTransitionStage completed = journal.Stage == SystemProxyTransitionStage.Releasing
                ? SystemProxyTransitionStage.Released : SystemProxyTransitionStage.RolledBack;
            await store.SaveAsync(journal with { Stage = completed }, CancellationToken.None).ConfigureAwait(false);
        }

        if (journal.PreviousOwnership is not null)
        {
            await SystemProxyEvidence.WriteAsync(
                    paths.ProxyOwnershipFile,
                    journal.PreviousOwnership,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (journal.CreatedBackup)
        {
            await AtomicFile.DeleteAsync(paths.ProxyOwnershipFile, CancellationToken.None).ConfigureAwait(false);
            await AtomicFile.DeleteAsync(paths.ProxyBackupFile, CancellationToken.None).ConfigureAwait(false);
        }

        await store.ClearAsync().ConfigureAwait(false);
        return SystemProxyTransactionRecoveryResult.Restored;
    }

    internal static bool CanRecover(
        ProxyRegistryState current,
        SystemProxyTransitionJournal journal)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(journal);

        int last = (int)journal.LastWriteStarted;
        if (last is < 0 or > 3) { return false; }

        ProxyRegistryState previous = journal.PreviousState;
        ProxyRegistryState intended = journal.IntendedState;
        ProxyRegistryState before = current.AsRecordedBy(previous);
        ProxyRegistryState after = current.AsRecordedBy(intended);
        if ((before.AutoDetect, before.NativeAutoDetect, before.AutoConfigUrl, before.NativeAutoConfigUrl)
                != (previous.AutoDetect, previous.NativeAutoDetect, previous.AutoConfigUrl, previous.NativeAutoConfigUrl)
            || (after.AutoDetect, after.NativeAutoDetect, after.AutoConfigUrl, after.NativeAutoConfigUrl)
                != (intended.AutoDetect, intended.NativeAutoDetect, intended.AutoConfigUrl, intended.NativeAutoConfigUrl))
        {
            return false;
        }

        ReadOnlySpan<bool> original =
        [
            (before.ProxyEnable, before.NativeProxyEnable) == (previous.ProxyEnable, previous.NativeProxyEnable),
            (before.ProxyServer, before.NativeProxyServer) == (previous.ProxyServer, previous.NativeProxyServer),
            (before.ProxyOverride, before.NativeProxyOverride) == (previous.ProxyOverride, previous.NativeProxyOverride)
        ];
        ReadOnlySpan<bool> applied =
        [
            (after.ProxyEnable, after.NativeProxyEnable) == (intended.ProxyEnable, intended.NativeProxyEnable),
            (after.ProxyServer, after.NativeProxyServer) == (intended.ProxyServer, intended.NativeProxyServer),
            (after.ProxyOverride, after.NativeProxyOverride) == (intended.ProxyOverride, intended.NativeProxyOverride)
        ];

        // Each marker precedes its write. Applying can have completed last or last-1 writes;
        // rollback may also have restored a prefix of those fields in the same registry order.
        int firstPossibleCount = journal.Stage == SystemProxyTransitionStage.Releasing ? 3 : Math.Max(0, last - 1);
        for (int count = firstPossibleCount; count <= last; count++)
        {
            int maxRestored = journal.Stage is SystemProxyTransitionStage.Restoring or SystemProxyTransitionStage.Releasing ? count : 0;
            for (int restored = 0; restored <= maxRestored; restored++)
            {
                if (!original[..restored].Contains(false) && !applied[restored..count].Contains(false)
                    && !original[count..].Contains(false)) { return true; }
            }
        }
        return false;
    }
}
