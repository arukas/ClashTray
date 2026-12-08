using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed record ConfigurationSwitchRequest(
    Guid OperationId,
    ConfigurationSwitchSource Source,
    string TargetConfigurationId,
    long? ExpectedNetworkRevision = null,
    bool RestartCore = true,
    bool ForceApply = false)
{
    public static ConfigurationSwitchRequest Create(
        ConfigurationSwitchSource source,
        string targetConfigurationId,
        long? expectedNetworkRevision = null,
        bool restartCore = true,
        bool forceApply = false) =>
        new(Guid.NewGuid(), source, targetConfigurationId, expectedNetworkRevision, restartCore, forceApply);

    internal void Validate()
    {
        if (OperationId == Guid.Empty)
        {
            throw new ArgumentException("Configuration switch operation ID is required.", nameof(OperationId));
        }

        if (string.IsNullOrWhiteSpace(TargetConfigurationId))
        {
            throw new ArgumentException("Configuration switch target ID is required.", nameof(TargetConfigurationId));
        }

        if (ExpectedNetworkRevision is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ExpectedNetworkRevision));
        }
    }
}

public sealed record ConfigurationSwitchRuntimeState(
    string? ActiveConfigurationId,
    bool CoreWasRunning,
    bool SystemProxyPreference,
    SystemProxyState SystemProxyState,
    bool TunPreference,
    TunState TunState,
    long ControllerGeneration,
    AppSettings? PreviousSettings = null);

public enum ConfigurationSwitchOutcome
{
    NoOp,
    Committed,
    Rejected,
    RolledBack,
    RollbackFailed
}

public sealed record ConfigurationSwitchResult(
    Guid OperationId,
    ConfigurationSwitchOutcome Outcome,
    ConfigurationSwitchStage Stage,
    ErrorCode ErrorCode,
    Exception? Failure = null,
    Exception? RollbackFailure = null)
{
    public string? CleanupWarning { get; init; }
}

public interface IConfigurationSwitchOperations
{
    public string? CurrentConfigurationId { get; }

    public Task<ConfigurationProfile?> ResolveCandidateAsync(
        string id,
        CancellationToken cancellationToken);

    public Task ValidateCandidateAsync(
        ConfigurationProfile candidate,
        CancellationToken cancellationToken);

    public Task<ConfigurationSwitchRuntimeState> CaptureStateAsync(
        CancellationToken cancellationToken);

    public Task ApplyAsync(
        ConfigurationSwitchContext context,
        CancellationToken cancellationToken);

    public Task RollbackAsync(
        ConfigurationSwitchContext context,
        Exception failure,
        CancellationToken cancellationToken);
}

public sealed class ConfigurationSwitchContext
{
    private readonly Func<ConfigurationSwitchJournal, CancellationToken, Task> _persistJournalAsync;

    internal ConfigurationSwitchContext(
        ConfigurationSwitchRequest request,
        ConfigurationProfile candidate,
        ConfigurationSwitchRuntimeState previousState,
        ConfigurationSwitchJournal journal,
        Func<ConfigurationSwitchJournal, CancellationToken, Task> persistJournalAsync)
    {
        Request = request;
        Candidate = candidate;
        PreviousState = previousState;
        Journal = journal;
        _persistJournalAsync = persistJournalAsync;
    }

    public ConfigurationSwitchRequest Request { get; }

    public ConfigurationProfile Candidate { get; }

    public ConfigurationSwitchRuntimeState PreviousState { get; }

    public ConfigurationSwitchJournal Journal { get; private set; }

    public async Task SetStageAsync(
        ConfigurationSwitchStage stage,
        CancellationToken cancellationToken = default)
    {
        ConfigurationSwitchJournal next = Journal.WithStage(stage);
        await _persistJournalAsync(next, cancellationToken);
        Journal = next;
    }
}

public sealed class ConfigurationSwitchCoordinator : IAsyncDisposable
{
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly ConfigurationSwitchJournalStore _journalStore;

    public ConfigurationSwitchCoordinator(ConfigurationSwitchJournalStore journalStore)
    {
        _journalStore = journalStore ?? throw new ArgumentNullException(nameof(journalStore));
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "A configuration switch must catch every operation failure to guarantee the rollback boundary.")]
    public async Task<ConfigurationSwitchResult> ExecuteAsync(
        ConfigurationSwitchRequest request,
        IConfigurationSwitchOperations operations,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(operations);
        request.Validate();
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            ConfigurationSwitchJournalLoadResult pending = await _journalStore.LoadPendingAsync(cancellationToken);
            ConfigurationSwitchJournal? prepared = pending.Journal;
            if ((pending.Message is not null && !pending.WasQuarantined)
                || (prepared is not null && (prepared.OperationId != request.OperationId
                    || prepared.Stage != ConfigurationSwitchStage.Prepared || prepared.Source != request.Source
                    || !string.Equals(prepared.CandidateConfigurationId, request.TargetConfigurationId, StringComparison.OrdinalIgnoreCase))))
            {
                return new ConfigurationSwitchResult(request.OperationId, ConfigurationSwitchOutcome.Rejected,
                    prepared?.Stage ?? ConfigurationSwitchStage.Prepared, ErrorCode.ConfigurationSwitchRecoveryRequired,
                    pending.Message is null ? null : new InvalidOperationException(pending.Message));
            }

            if (!request.ForceApply
                && string.Equals(
                    operations.CurrentConfigurationId,
                    request.TargetConfigurationId,
                    StringComparison.OrdinalIgnoreCase))
            {
                ConfigurationSwitchResult noOp = new(request.OperationId, ConfigurationSwitchOutcome.NoOp,
                    ConfigurationSwitchStage.Committed, ErrorCode.None);
                if (prepared is null) { return noOp; }

                ConfigurationSwitchJournal committed = prepared.WithStage(ConfigurationSwitchStage.Committed);
                await _journalStore.SaveAsync(committed, cancellationToken);
                return noOp with { CleanupWarning = await _journalStore.TryClearCompletedAsync(committed) };
            }

            ConfigurationProfile? candidate = await operations.ResolveCandidateAsync(
                request.TargetConfigurationId,
                cancellationToken);
            if (candidate is null)
            {
                return new ConfigurationSwitchResult(
                    request.OperationId,
                    ConfigurationSwitchOutcome.Rejected,
                    ConfigurationSwitchStage.Prepared,
                    ErrorCode.ConfigurationSwitchTargetNotFound);
            }

            await operations.ValidateCandidateAsync(candidate, cancellationToken);
            ConfigurationSwitchRuntimeState previousState =
                await operations.CaptureStateAsync(cancellationToken);
            ConfigurationSwitchJournal journal = ConfigurationSwitchJournal.Create(
                request.OperationId, request.Source, candidate.Id, previousState);
            if (prepared is not null)
            {
                journal = journal with { ContentBackupId = prepared.ContentBackupId, StartedAtUtc = prepared.StartedAtUtc };
            }

            ConfigurationSwitchContext context = new(
                request,
                candidate,
                previousState,
                journal,
                (currentJournal, token) => _journalStore.SaveAsync(currentJournal, token));

            await context.SetStageAsync(
                ConfigurationSwitchStage.CandidateValidated,
                cancellationToken);
            try
            {
                await operations.ApplyAsync(context, cancellationToken);
                await context.SetStageAsync(ConfigurationSwitchStage.Committed, CancellationToken.None);
            }
            catch (Exception failure)
            {
                Exception? rollbackFailure = null;
                try
                {
                    await context.SetStageAsync(
                        ConfigurationSwitchStage.RollingBack,
                        CancellationToken.None);
                }
                catch (Exception journalFailure)
                {
                    rollbackFailure = journalFailure;
                }

                try
                {
                    await operations.RollbackAsync(context, failure, CancellationToken.None);
                }
                catch (Exception compensationFailure)
                {
                    rollbackFailure = CombineFailures(rollbackFailure, compensationFailure);
                }

                if (rollbackFailure is null)
                {
                    try
                    {
                        await context.SetStageAsync(ConfigurationSwitchStage.RolledBack, CancellationToken.None);
                    }
                    catch (Exception cleanupFailure)
                    {
                        rollbackFailure = cleanupFailure;
                    }
                }

                if (rollbackFailure is null)
                {
                    return new ConfigurationSwitchResult(
                        request.OperationId,
                        ConfigurationSwitchOutcome.RolledBack,
                        ConfigurationSwitchStage.RollingBack,
                        ErrorCode.ConfigurationSwitchFailed,
                        failure) { CleanupWarning = await _journalStore.TryClearCompletedAsync(context.Journal) };
                }

                try
                {
                    await context.SetStageAsync(
                        ConfigurationSwitchStage.RollbackFailed,
                        CancellationToken.None);
                }
                catch (Exception journalFailure)
                {
                    rollbackFailure = CombineFailures(rollbackFailure, journalFailure);
                }

                return new ConfigurationSwitchResult(
                    request.OperationId,
                    ConfigurationSwitchOutcome.RollbackFailed,
                    ConfigurationSwitchStage.RollbackFailed,
                    ErrorCode.ConfigurationSwitchRollbackFailed,
                    failure,
                    rollbackFailure);
            }

            return new ConfigurationSwitchResult(
                request.OperationId,
                ConfigurationSwitchOutcome.Committed,
                ConfigurationSwitchStage.Committed,
                ErrorCode.None) { CleanupWarning = await _journalStore.TryClearCompletedAsync(context.Journal) };
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private static Exception CombineFailures(Exception? previous, Exception current) =>
        previous is null
            ? current
            : new AggregateException(
                "Configuration switch compensation and recovery journaling both failed.",
                previous,
                current);

    public ValueTask DisposeAsync()
    {
        _operationLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
