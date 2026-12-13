namespace ClashTray.Core;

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

    internal async Task CompleteRecoveryAsync(SystemProxyTransitionJournal journal)
    {
        if (journal.PreviousOwnership is not null)
        {
            await SystemProxyEvidence.WriteAsync(
                    _paths.ProxyOwnershipFile,
                    journal.PreviousOwnership,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        else if (journal.CreatedBackup)
        {
            await AtomicFile.DeleteAsync(_paths.ProxyOwnershipFile, CancellationToken.None).ConfigureAwait(false);
            await AtomicFile.DeleteAsync(_paths.ProxyBackupFile, CancellationToken.None).ConfigureAwait(false);
        }

        await ClearAsync().ConfigureAwait(false);
    }
}
