using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

/// <summary>
/// Owns the subscription commit pipeline after the runtime has downloaded and
/// validated content outside the global operation gate: re-read checks,
/// persistent backup, configuration switch execution, rollback and journal
/// cleanup. The runtime keeps admission (subscription and operation gates) and
/// delegates the commit body here once both locks are held.
/// </summary>
internal sealed class SubscriptionRefreshCoordinator
{
    private readonly ConfigurationStore _configurationStore;
    private readonly Func<CancellationToken, Task<ConfigurationSwitchRuntimeState>> _captureSwitchState;
    private readonly ConfigurationSwitchJournalStore _configurationSwitchJournalStore;
    private readonly RuntimeLogCoordinator _logs;
    private readonly RuntimeStateStore _stateStore;
    private readonly Func<AppSettings> _settingsAccessor;
    private readonly Action<SubscriptionState, string?> _updateSubscriptionState;
    private readonly Func<ConfigurationSwitchRequest, OperationGate.Lease, CancellationToken, Task<ConfigurationSwitchResult>> _executeConfigurationSwitch;
    private readonly Func<CancellationToken, Task> _refreshConfigurationSnapshot;
    private readonly Action _publish;

    public SubscriptionRefreshCoordinator(
        ConfigurationStore configurationStore,
        Func<CancellationToken, Task<ConfigurationSwitchRuntimeState>> captureSwitchState,
        ConfigurationSwitchJournalStore configurationSwitchJournalStore,
        RuntimeLogCoordinator logs,
        RuntimeStateStore stateStore,
        Func<AppSettings> settingsAccessor,
        Action<SubscriptionState, string?> updateSubscriptionState,
        Func<ConfigurationSwitchRequest, OperationGate.Lease, CancellationToken, Task<ConfigurationSwitchResult>> executeConfigurationSwitch,
        Func<CancellationToken, Task> refreshConfigurationSnapshot,
        Action publish)
    {
        ArgumentNullException.ThrowIfNull(configurationStore);
        ArgumentNullException.ThrowIfNull(captureSwitchState);
        ArgumentNullException.ThrowIfNull(configurationSwitchJournalStore);
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(stateStore);
        ArgumentNullException.ThrowIfNull(settingsAccessor);
        ArgumentNullException.ThrowIfNull(updateSubscriptionState);
        ArgumentNullException.ThrowIfNull(executeConfigurationSwitch);
        ArgumentNullException.ThrowIfNull(refreshConfigurationSnapshot);
        ArgumentNullException.ThrowIfNull(publish);
        _configurationStore = configurationStore;
        _captureSwitchState = captureSwitchState;
        _configurationSwitchJournalStore = configurationSwitchJournalStore;
        _logs = logs;
        _stateStore = stateStore;
        _settingsAccessor = settingsAccessor;
        _updateSubscriptionState = updateSubscriptionState;
        _executeConfigurationSwitch = executeConfigurationSwitch;
        _refreshConfigurationSnapshot = refreshConfigurationSnapshot;
        _publish = publish;
    }

    private async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        ConfigurationSwitchJournalLoadResult pending = await _configurationSwitchJournalStore.LoadPendingAsync(cancellationToken);
        if (pending.Journal is not null || (pending.Message is not null && !pending.WasQuarantined))
        {
            throw new InvalidOperationException(pending.Message ?? "配置切换仍待恢复。请检查核心和 TUN 状态后再次刷新订阅。");
        }
    }

    public async Task UpdateMetadataAsync(ConfigurationProfile profile, CancellationToken cancellationToken)
    {
        await EnsureReadyAsync(cancellationToken);
        await _configurationStore.SaveMetadataAsync(profile, cancellationToken);
        await _refreshConfigurationSnapshot(CancellationToken.None);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Subscription refresh runs unattended; every failure is converted into a typed per-profile result and state update.")]
    public async Task<ConfigurationProfile> CommitCoreLockedAsync(
        ConfigurationProfile profile,
        SubscriptionDownload download,
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(profile);

        // The persisted settings selection is authoritative. Legacy IsActive
        // metadata on a profile must not cause an inactive subscription to be
        // applied after a queued refresh.
        bool shouldRemainActive = string.Equals(
            profile.Id,
            _settingsAccessor().ActiveConfigurationId,
            StringComparison.OrdinalIgnoreCase);
        await EnsureReadyAsync(cancellationToken);

        ConfigurationProfileBackup? contentBackup = null;
        Guid operationId = Guid.NewGuid();
        try
        {
            if (shouldRemainActive)
            {
                ConfigurationSwitchRuntimeState previousState = await _captureSwitchState(cancellationToken);
                contentBackup = await _configurationStore.CaptureBackupAsync(profile, cancellationToken);
                Guid backupId = Guid.NewGuid();
                ConfigurationSwitchJournal preparedJournal = ConfigurationSwitchJournal.Create(
                    operationId, ConfigurationSwitchSource.SubscriptionRefresh, profile.Id, previousState)
                    .WithContentBackup(backupId);
                await _configurationSwitchJournalStore.SaveAsync(preparedJournal.WithStage(ConfigurationSwitchStage.PreparingBackup), cancellationToken);
                await _configurationStore.SavePersistentBackupAsync(backupId, profile, contentBackup, cancellationToken);
                await _configurationSwitchJournalStore.SaveAsync(preparedJournal, cancellationToken);
            }

            _updateSubscriptionState(SubscriptionState.Validating, null);
            ConfigurationImportResult update = await _configurationStore.CommitSubscriptionDownloadAsync(
                download,
                profile,
                cancellationToken);
            _updateSubscriptionState(SubscriptionState.Applying, null);
            if (shouldRemainActive)
            {
                ConfigurationSwitchRequest request = new(
                    operationId,
                    ConfigurationSwitchSource.SubscriptionRefresh,
                    profile.Id,
                    RestartCore: update.ContentChanged,
                    ForceApply: update.ContentChanged);
                ConfigurationSwitchResult result = await _executeConfigurationSwitch(
                    request,
                    operationLease,
                    cancellationToken);
                if (result.Outcome == ConfigurationSwitchOutcome.NoOp)
                {
                    await _refreshConfigurationSnapshot(cancellationToken);
                }
            }
            else
            {
                await _refreshConfigurationSnapshot(cancellationToken);
            }

            if (shouldRemainActive && !update.ContentChanged)
            {
                _logs.AddApplicationLog(new LogEntry(
                    DateTimeOffset.UtcNow,
                    "ClashTray",
                    "info",
                    "订阅内容 SHA-256 未变化，已跳过 Mihomo 重启。"));
                _stateStore.Update(snapshot => snapshot with { Logs = _logs.Snapshot() });
                _publish();
            }

            _updateSubscriptionState(SubscriptionState.Succeeded, null);
            return update.Profile;
        }
        catch (Exception failure) when (contentBackup is not null)
        {
            try
            {
                await RecoverPreparedRefreshAsync(operationId, contentBackup);
            }
            catch (Exception recoveryFailure)
            {
                throw new InvalidOperationException("订阅更新失败，旧配置恢复尚未完成。",
                    new AggregateException(failure, recoveryFailure));
            }

            throw;
        }
    }

    private async Task RecoverPreparedRefreshAsync(Guid operationId, ConfigurationProfileBackup backup)
    {
        ConfigurationSwitchJournalLoadResult current = await _configurationSwitchJournalStore.LoadAsync(CancellationToken.None);
        if (current.Journal is not { } journal || journal.OperationId != operationId)
        {
            return;
        }

        // The switch coordinator owns rollback once it advances past Prepared.
        // A Prepared record can also mean a two-file content write failed halfway through.
        if (journal.Stage == ConfigurationSwitchStage.Prepared)
        {
            await ConfigurationStore.RestoreBackupAsync(backup, CancellationToken.None);
            await _refreshConfigurationSnapshot(CancellationToken.None);
            journal = journal.WithStage(ConfigurationSwitchStage.RolledBack);
            await _configurationSwitchJournalStore.SaveAsync(journal, CancellationToken.None);
        }

        if (journal.OnlyCleanupRemains
            && await _configurationSwitchJournalStore.TryClearCompletedAsync(journal) is { } warning)
        {
            _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "warning", warning));
        }
    }
}
