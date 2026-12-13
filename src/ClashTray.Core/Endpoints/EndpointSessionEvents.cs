using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed class EndpointSessionStatusEventArgs : EventArgs
{
    public EndpointSessionStatusEventArgs(
        EndpointDescriptor endpoint,
        EndpointSessionState state,
        long generation,
        long selectionRevision,
        DateTimeOffset? lastConfirmedAt,
        int attempt,
        TimeSpan? nextRetryDelay,
        string? errorMessage,
        ErrorCode errorCode = ErrorCode.None)
    {
        Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        State = state;
        Generation = generation;
        SelectionRevision = selectionRevision;
        LastConfirmedAt = lastConfirmedAt;
        Attempt = attempt;
        NextRetryDelay = nextRetryDelay;
        ErrorMessage = ErrorSanitizer.SanitizeNullable(errorMessage);
        ErrorCode = errorCode;
    }

    public EndpointDescriptor Endpoint { get; }

    public EndpointSessionState State { get; }

    public long Generation { get; }

    public long SelectionRevision { get; }

    public DateTimeOffset? LastConfirmedAt { get; }

    public int Attempt { get; }

    public TimeSpan? NextRetryDelay { get; }

    public string? ErrorMessage { get; }

    public ErrorCode ErrorCode { get; }
}

internal sealed class EndpointSessionEvents(
    EndpointSessionManager sender, object gate, Func<EndpointSessionStatusEventArgs, bool> isCurrent)
{
    private readonly SnapshotPublicationQueue _publications = new(gate);
    private int _reportedObserverFailure;

    internal event EventHandler<EndpointSessionStatusEventArgs>? StatusChanged;

    internal void Publish(EndpointSessionStatusEventArgs status) => _publications.Publish(() =>
        isCurrent(status) ? new SnapshotPublication(null, () => NotifyObservers(status)) : null);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An observer cannot change the handshake outcome or interrupt delivery to subsequent observers.")]
    private void NotifyObservers(EndpointSessionStatusEventArgs status)
    {
        foreach (EventHandler<EndpointSessionStatusEventArgs> observer in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try { observer(sender, status); }
            catch (Exception failure)
            {
                if (Interlocked.Exchange(ref _reportedObserverFailure, 1) == 0)
                {
                    System.Diagnostics.Trace.TraceError("Endpoint status observer failed: {0}", ErrorSanitizer.Sanitize(failure));
                }
            }
        }
    }
}
