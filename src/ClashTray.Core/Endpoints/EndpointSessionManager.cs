using System.Net;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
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

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Security",
    "CA5394:Do not use insecure randomness",
    Justification = "Backoff jitter is scheduling noise and is never used for security or identity.")]
public sealed class EndpointSessionBackoffPolicy
{
    private const long MaximumDelayTicks = 30 * TimeSpan.TicksPerSecond;
    private static readonly TimeSpan[] DefaultDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    private readonly TimeSpan[] _delays;
    private readonly object _randomGate = new();
    private readonly TimeSpan _maxJitter;
    private readonly Random _random;

    public EndpointSessionBackoffPolicy(
        IReadOnlyList<TimeSpan>? delays = null,
        TimeSpan? maxJitter = null,
        Random? random = null)
    {
        _delays = (delays ?? DefaultDelays).ToArray();
        if (_delays.Length == 0 || _delays.Any(delay => delay <= TimeSpan.Zero))
        {
            throw new ArgumentException("Backoff delays must contain only positive values.", nameof(delays));
        }

        _maxJitter = maxJitter ?? TimeSpan.FromMilliseconds(250);
        if (_maxJitter < TimeSpan.Zero || _maxJitter > TimeSpan.FromMinutes(1))
        {
            throw new ArgumentOutOfRangeException(nameof(maxJitter));
        }

        _random = random ?? Random.Shared;
    }

    public TimeSpan GetDelay(int retryAttempt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retryAttempt);

        long baseTicks = _delays[Math.Min(retryAttempt - 1, _delays.Length - 1)].Ticks;
        if (_maxJitter == TimeSpan.Zero)
        {
            return TimeSpan.FromTicks(Math.Min(baseTicks, MaximumDelayTicks));
        }

        double randomFactor;
        lock (_randomGate)
        {
            randomFactor = (_random.NextDouble() * 2) - 1;
        }

        long jitterTicks = (long)(_maxJitter.Ticks * randomFactor);
        // A larger base always saturates, even at the most negative jitter.
        long boundedBase = Math.Min(baseTicks, MaximumDelayTicks + _maxJitter.Ticks);
        return TimeSpan.FromTicks(Math.Clamp(boundedBase + jitterTicks, TimeSpan.TicksPerMillisecond, MaximumDelayTicks));
    }
}

public sealed class EndpointSessionManager : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly SnapshotPublicationQueue _publications;
    private int _reportedObserverFailure;
    private readonly EndpointSessionBackoffPolicy _backoffPolicy;
    private readonly IEndpointSessionConnector _connector;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private EndpointDescriptor _localEndpoint;
    private EndpointSession? _current;
    private long _generation;
    private long _probeGeneration;
    private bool _disposed;
    private SelectionOperation? _operation;
    private EndpointSessionStatusEventArgs _status;

    public EndpointSessionManager(
        EndpointDescriptor localEndpoint,
        IEndpointSessionConnector connector,
        EndpointSessionBackoffPolicy? backoffPolicy = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        EndpointDescriptorValidator.ValidatePermanentLocal(localEndpoint);
        _publications = new SnapshotPublicationQueue(_gate);
        _localEndpoint = localEndpoint;
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
        _backoffPolicy = backoffPolicy ?? new EndpointSessionBackoffPolicy();
        _delayAsync = delayAsync ?? Task.Delay;
        _status = new EndpointSessionStatusEventArgs(
            _localEndpoint,
            EndpointSessionState.Disconnected,
            generation: 0,
            selectionRevision: 0,
            lastConfirmedAt: null,
            attempt: 0,
            nextRetryDelay: null,
            errorMessage: null);
    }

    public event EventHandler<EndpointSessionStatusEventArgs>? StatusChanged;

    public EndpointDescriptor LocalEndpoint
    {
        get
        {
            lock (_gate)
            {
                return _localEndpoint;
            }
        }
    }

    public void UpdateLocalEndpoint(EndpointDescriptor endpoint)
    {
        EndpointDescriptorValidator.ValidatePermanentLocal(endpoint);
        EndpointSessionStatusEventArgs? updatedStatus = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_localEndpoint == endpoint)
            {
                return;
            }

            _localEndpoint = endpoint;
            if (_status.Endpoint.Kind == EndpointKind.Local)
            {
                updatedStatus = _status = new EndpointSessionStatusEventArgs(
                    endpoint,
                    EndpointSessionState.Disconnected,
                    Interlocked.Increment(ref _generation),
                    _status.SelectionRevision + 1,
                    lastConfirmedAt: null,
                    attempt: 0,
                    nextRetryDelay: null,
                    errorMessage: null);
            }
        }

        if (updatedStatus is not null)
        {
            RaiseStatusChanged(updatedStatus);
        }
    }

    public EndpointSession? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public EndpointSessionStatusEventArgs Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    internal (EndpointSessionStatusEventArgs Status, EndpointSession? Session) CaptureSelection()
    {
        lock (_gate) { return (_status, _current); }
    }

    public Task<EndpointSession?> SelectAsync(
        EndpointDescriptor endpoint,
        CancellationToken cancellationToken = default) => SelectAsync(endpoint, null, cancellationToken);

    internal Task<EndpointSession?> SelectAsync(EndpointDescriptor endpoint, Action<long>? accepted, CancellationToken cancellationToken)
    {
        EndpointDescriptorValidator.ValidateForActiveSession(endpoint);
        return SelectCoreAsync(endpoint, accepted, cancellationToken);
    }

    public async Task<EndpointHandshakeResult> TestAsync(
        EndpointDescriptor endpoint,
        CancellationToken cancellationToken = default)
    {
        EndpointDescriptorValidator.ValidateForActiveSession(endpoint);

        long probeGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            probeGeneration = Interlocked.Increment(ref _probeGeneration);
        }

        using CancellationTokenSource probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeCancellation.Token,
            cancellationToken);
        await using EndpointSession session = await _connector.ConnectAsync(
                endpoint,
                probeGeneration,
                selectionRevision: 1,
                probeCancellation.Token)
            .ConfigureAwait(false);
        return session.Handshake;
    }

    public Task DisconnectAsync() => DisconnectAsync(CancellationToken.None);

    internal async Task<bool> DisconnectAsync(CancellationToken cancellationToken,
        Func<EndpointSessionStatusEventArgs, bool>? matches = null, Action<long>? accepted = null)
    {
        EndpointSession? previousSession;
        SelectionOperation? previousOperation;
        EndpointSessionStatusEventArgs status;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (matches is not null && !matches(_status)) { return false; }
            (previousSession, previousOperation, status) = DetachUnderLock();
        }

        accepted?.Invoke(status.SelectionRevision);
        _ = CancelAndDisposeOperationAsync(previousOperation);
        await ReleaseAndPublishAsync(previousSession, status).WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private (EndpointSession? Session, SelectionOperation? Operation, EndpointSessionStatusEventArgs Status) DetachUnderLock()
    {
        EndpointSession? session = _current;
        SelectionOperation? operation = _operation;
        _current = null;
        _operation = null;
        _status = new EndpointSessionStatusEventArgs(
            _localEndpoint, EndpointSessionState.Disconnected, Interlocked.Increment(ref _generation),
            _status.SelectionRevision + 1, lastConfirmedAt: null, attempt: 0, nextRetryDelay: null, errorMessage: null);
        return (session, operation, _status);
    }

    public async ValueTask DisposeAsync()
    {
        EndpointSession? previousSession;
        SelectionOperation? previousOperation;
        EndpointSessionStatusEventArgs status;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            (previousSession, previousOperation, status) = DetachUnderLock();
        }

        _ = CancelAndDisposeOperationAsync(previousOperation);
        await _lifetimeCancellation.CancelAsync();
        await ReleaseAndPublishAsync(previousSession, status).ConfigureAwait(false);
        _lifetimeCancellation.Dispose();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The selection operation owns this linked token source until its replacement or manager disposal.")]
    private async Task<EndpointSession?> SelectCoreAsync(
        EndpointDescriptor endpoint,
        Action<long>? accepted, CancellationToken cancellationToken)
    {
        EndpointSession? previousSession;
        SelectionOperation? previousOperation;
        SelectionOperation operation;
        EndpointSessionStatusEventArgs connectingStatus;
        lock (_gate)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            previousSession = _current;
            _current = null;
            previousOperation = _operation;
            long generation = Interlocked.Increment(ref _generation);
            long selectionRevision = _status.SelectionRevision + 1;
            CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
                _lifetimeCancellation.Token);
            operation = new SelectionOperation(endpoint, generation, selectionRevision, cancellation);
            _operation = operation;
            connectingStatus = new EndpointSessionStatusEventArgs(
                endpoint,
                EndpointSessionState.Connecting,
                generation,
                selectionRevision,
                lastConfirmedAt: null,
                attempt: 0,
                nextRetryDelay: null,
                errorMessage: null);
            _status = connectingStatus;
        }

        accepted?.Invoke(operation.SelectionRevision);
        _ = CancelAndDisposeOperationAsync(previousOperation);
        // Selecting an endpoint is an accepted session-side effect. The caller
        // may stop waiting, but its token must not cancel the shared selection
        // or make a later caller observe a half-committed session.
        return await RunSelectionAsync(operation, previousSession, connectingStatus)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<EndpointSession?> RunSelectionAsync(
        SelectionOperation operation, EndpointSession? previousSession, EndpointSessionStatusEventArgs connectingStatus)
    {
        int attempt = 0;
        try
        {
            await ReleaseAndPublishAsync(previousSession, connectingStatus).ConfigureAwait(false);
            while (true)
            {
                if (operation.Cancellation.IsCancellationRequested) { return null; }
                attempt++;
                try
                {
                    EndpointSession session = await _connector.ConnectAsync(
                            operation.Endpoint,
                            operation.Generation,
                            operation.SelectionRevision,
                            operation.Cancellation.Token)
                        .ConfigureAwait(false);
                    ArgumentNullException.ThrowIfNull(session);

                    EndpointSessionStatusEventArgs? connectedStatus = null;
                    lock (_gate)
                    {
                        if (IsCurrentUnsafe(operation)
                            && session.Generation == operation.Generation
                            && session.SelectionRevision == operation.SelectionRevision
                            && session.Endpoint.Id == operation.Endpoint.Id)
                        {
                            _current = session;
                            connectedStatus = new EndpointSessionStatusEventArgs(
                                operation.Endpoint,
                                EndpointSessionState.Connected,
                                operation.Generation,
                                operation.SelectionRevision,
                                session.ConnectedAt,
                                attempt,
                                nextRetryDelay: null,
                                errorMessage: null);
                            _status = connectedStatus;
                        }
                    }

                    if (connectedStatus is null)
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        return null;
                    }

                    RaiseStatusChanged(connectedStatus);
                    lock (_gate) { return ReferenceEquals(_current, session) ? session : null; }
                }
                catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
                {
                    EndpointSessionStatusEventArgs? disconnectedStatus = TrySetDisconnected(operation);
                    if (disconnectedStatus is not null)
                    {
                        RaiseStatusChanged(disconnectedStatus);
                    }

                    return null;
                }
                catch (Exception exception) when (IsExpectedConnectionFailure(exception))
                {
                    (EndpointSessionState failureState, bool isTransient, ErrorCode errorCode) =
                        ClassifyFailure(exception);
                    if (!isTransient)
                    {
                        EndpointSessionStatusEventArgs? failureStatus = TrySetFailure(
                            operation,
                            failureState,
                            attempt,
                            ErrorSanitizer.Sanitize(exception),
                            errorCode);
                        if (failureStatus is not null)
                        {
                            RaiseStatusChanged(failureStatus);
                        }

                        return null;
                    }

                    TimeSpan delay = _backoffPolicy.GetDelay(attempt);
                    EndpointSessionStatusEventArgs? retryStatus = TrySetRetrying(
                        operation,
                        attempt,
                        delay,
                        ErrorSanitizer.Sanitize(exception),
                        errorCode);
                    if (retryStatus is null)
                    {
                        return null;
                    }

                    RaiseStatusChanged(retryStatus);
                    try
                    {
                        await _delayAsync(delay, operation.Cancellation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
                    {
                        EndpointSessionStatusEventArgs? disconnectedStatus = TrySetDisconnected(operation);
                        if (disconnectedStatus is not null)
                        {
                            RaiseStatusChanged(disconnectedStatus);
                        }

                        return null;
                    }
                }
            }
        }
        finally
        {
            operation.Completion.TrySetResult(null);
        }
    }

    private EndpointSessionStatusEventArgs? TrySetDisconnected(SelectionOperation operation)
    {
        lock (_gate)
        {
            if (!IsCurrentUnsafe(operation))
            {
                return null;
            }

            EndpointSessionStatusEventArgs status = new(
                operation.Endpoint,
                EndpointSessionState.Disconnected,
                operation.Generation,
                operation.SelectionRevision,
                lastConfirmedAt: null,
                attempt: 0,
                nextRetryDelay: null,
                errorMessage: null);
            _status = status;
            return status;
        }
    }

    private EndpointSessionStatusEventArgs? TrySetRetrying(
        SelectionOperation operation,
        int attempt,
        TimeSpan delay,
        string errorMessage,
        ErrorCode errorCode)
    {
        lock (_gate)
        {
            if (!IsCurrentUnsafe(operation))
            {
                return null;
            }

            EndpointSessionStatusEventArgs status = new(
                operation.Endpoint,
                EndpointSessionState.Reconnecting,
                operation.Generation,
                operation.SelectionRevision,
                lastConfirmedAt: null,
                attempt,
                delay,
                errorMessage,
                errorCode);
            _status = status;
            return status;
        }
    }

    private EndpointSessionStatusEventArgs? TrySetFailure(
        SelectionOperation operation,
        EndpointSessionState state,
        int attempt,
        string errorMessage,
        ErrorCode errorCode)
    {
        lock (_gate)
        {
            if (!IsCurrentUnsafe(operation))
            {
                return null;
            }

            EndpointSessionStatusEventArgs status = new(
                operation.Endpoint,
                state,
                operation.Generation,
                operation.SelectionRevision,
                lastConfirmedAt: null,
                attempt,
                nextRetryDelay: null,
                errorMessage,
                errorCode);
            _status = status;
            return status;
        }
    }

    private bool IsCurrentUnsafe(SelectionOperation operation) =>
        !_disposed
        && ReferenceEquals(_operation, operation)
        && _generation == operation.Generation;

    private void RaiseStatusChanged(EndpointSessionStatusEventArgs status) => _publications.Publish(() =>
        ReferenceEquals(_status, status) ? new SnapshotPublication(null, () => NotifyObservers(status)) : null);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031", Justification = "An observer cannot change the handshake outcome or interrupt delivery to subsequent observers.")]
    private void NotifyObservers(EndpointSessionStatusEventArgs status)
    {
        foreach (EventHandler<EndpointSessionStatusEventArgs> observer in Delegate.EnumerateInvocationList(StatusChanged))
        {
            try { observer(this, status); }
            catch (Exception failure)
            {
                if (Interlocked.Exchange(ref _reportedObserverFailure, 1) == 0)
                {
                    System.Diagnostics.Trace.TraceError("Endpoint status observer failed: {0}", ErrorSanitizer.Sanitize(failure));
                }
            }
        }
    }

    private async Task ReleaseAndPublishAsync(EndpointSession? session, EndpointSessionStatusEventArgs status)
    {
        // Both HttpClient disposal and status observers can invoke blocking callbacks.
        // Hand the caller its cancellable wait before running either one.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (session is not null)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        RaiseStatusChanged(status);
    }

    private static async Task CancelAndDisposeOperationAsync(SelectionOperation? operation)
    {
        if (operation is null)
        {
            return;
        }

        try
        {
            await operation.Cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        await operation.Completion.Task.ConfigureAwait(false);
        operation.Cancellation.Dispose();
    }

    private static bool IsExpectedConnectionFailure(Exception exception) =>
        exception is EndpointSessionConnectException
            or HttpRequestException
            or WebSocketException
            or TimeoutException
            or AuthenticationException
            or CryptographicException
            or IOException;

    private static (EndpointSessionState State, bool IsTransient, ErrorCode ErrorCode) ClassifyFailure(
        Exception exception)
    {
        if (exception is EndpointSessionConnectException endpointException)
        {
            return (
                endpointException.FailureState,
                endpointException.IsTransient,
                endpointException.ErrorCode);
        }

        if (exception is HttpRequestException httpException)
        {
            if (httpException.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (
                    EndpointSessionState.AuthenticationFailed,
                    false,
                    ErrorCode.EndpointAuthenticationFailed);
            }

            if (httpException.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return (
                    EndpointSessionState.Incompatible,
                    false,
                    ErrorCode.EndpointIncompatible);
            }

            if (httpException.InnerException is AuthenticationException)
            {
                return (
                    EndpointSessionState.CertificateFailed,
                    false,
                    ErrorCode.EndpointCertificateFailed);
            }
        }

        if (exception is AuthenticationException or CryptographicException)
        {
            return (
                EndpointSessionState.CertificateFailed,
                false,
                ErrorCode.EndpointCertificateFailed);
        }

        return (EndpointSessionState.Failed, true, ErrorCode.EndpointTransportFailed);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class SelectionOperation
    {
        public SelectionOperation(
            EndpointDescriptor endpoint,
            long generation,
            long selectionRevision,
            CancellationTokenSource cancellation)
        {
            Endpoint = endpoint;
            Generation = generation;
            SelectionRevision = selectionRevision;
            Cancellation = cancellation;
        }

        public EndpointDescriptor Endpoint { get; }

        public long Generation { get; }

        public long SelectionRevision { get; }

        public CancellationTokenSource Cancellation { get; }

        public TaskCompletionSource<object?> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
