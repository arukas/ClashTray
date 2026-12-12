using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record ConfigurationSwitchEffects(
    Func<OperationGate.Lease, CancellationToken, Task> StopCore,
    Func<OperationGate.Lease, CancellationToken, Task> StartCore,
    Func<OperationGate.Lease, CancellationToken, Task> RestartCore,
    Func<ConfigurationProfile, CancellationToken, Task> Promote,
    Func<ConfigurationProfile, CancellationToken, Task> Commit,
    Func<ConfigurationSwitchRuntimeState, CancellationToken, Task> Restore,
    Func<bool> IsCoreHealthy,
    Action Publish,
    Func<OperationGate.Lease, CancellationToken, Task>? RecoverFailedStop = null,
    Func<ConfigurationProfile, CancellationToken, Task<bool>>? TryReloadSubscription = null);

// An operation-scoped adapter: its lease is immutable and belongs to exactly
// one coordinator invocation. It cannot borrow another invocation's lease.
internal sealed class ConfigurationSwitchOperations(
    OperationGate.Lease lease, ConfigurationStore store, Func<AppSettings> settings,
    Func<CancellationToken, Task<ConfigurationSwitchRuntimeState>> captureState,
    ConfigurationSwitchEffects effects) : IConfigurationSwitchOperations
{
    private bool _stopUnconfirmed;

    public string? CurrentConfigurationId => settings().ActiveConfigurationId;
    public Task<ConfigurationProfile?> ResolveCandidateAsync(string id, CancellationToken cancellationToken) =>
        store.FindAsync(id, cancellationToken);
    public Task ValidateCandidateAsync(ConfigurationProfile candidate, CancellationToken cancellationToken) =>
        store.ValidateCandidateAsync(candidate, cancellationToken);
    public Task<ConfigurationSwitchRuntimeState> CaptureStateAsync(CancellationToken cancellationToken) => captureState(cancellationToken);

    public async Task ApplyAsync(ConfigurationSwitchContext context, CancellationToken cancellationToken)
    {
        bool restartCore = context.Request.RestartCore && context.PreviousState.CoreWasRunning;
        if (restartCore && context.Request.Source == ConfigurationSwitchSource.SubscriptionRefresh
            && context.Journal.ContentBackupId.HasValue && effects.TryReloadSubscription is { } reload
            && string.Equals(context.PreviousState.ActiveConfigurationId, context.Candidate.Id, StringComparison.OrdinalIgnoreCase))
        {
            restartCore = !await reload(context.Candidate, cancellationToken).ConfigureAwait(false);
        }
        if (restartCore)
        {
            _stopUnconfirmed = true;
            await effects.StopCore(lease, cancellationToken).ConfigureAwait(false);
            _stopUnconfirmed = false;
            await context.SetStageAsync(ConfigurationSwitchStage.NetworkStateSafeguarded, CancellationToken.None).ConfigureAwait(false);
        }
        await effects.Promote(context.Candidate, cancellationToken).ConfigureAwait(false);
        await context.SetStageAsync(ConfigurationSwitchStage.RuntimePromoted, CancellationToken.None).ConfigureAwait(false);
        if (restartCore)
        {
            await effects.StartCore(lease, cancellationToken).ConfigureAwait(false);
            if (!effects.IsCoreHealthy()) { throw new InvalidOperationException("切换后的 Mihomo 核心健康检查失败。"); }
            await context.SetStageAsync(ConfigurationSwitchStage.CoreRestarted, CancellationToken.None).ConfigureAwait(false);
        }
        if (context.Request.Source is ConfigurationSwitchSource.NetworkRule or ConfigurationSwitchSource.NetworkDefault)
        {
            // A newer observation can supersede this candidate while the core is starting.
            cancellationToken.ThrowIfCancellationRequested();
        }
        await effects.Commit(context.Candidate, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task RollbackAsync(ConfigurationSwitchContext context, Exception failure, CancellationToken cancellationToken)
    {
        if (context.Journal.ContentBackupId is Guid backupId
            && !await store.RestorePersistentBackupAsync(backupId, context.Candidate.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("缺少订阅备份，无法恢复旧配置。");
        }

        await effects.Restore(context.PreviousState, cancellationToken).ConfigureAwait(false);
        if (context.PreviousState.CoreWasRunning)
        {
            Func<OperationGate.Lease, CancellationToken, Task>? recover = _stopUnconfirmed ? effects.RecoverFailedStop : effects.RestartCore;
            if (recover is null) { throw new InvalidOperationException("无法确认原核心的停止结果。"); }
            await recover(lease, cancellationToken).ConfigureAwait(false);
            if (!effects.IsCoreHealthy()) { throw new InvalidOperationException("旧配置核心恢复后的健康检查失败。"); }
        }
        effects.Publish();
    }
}
