namespace ClashTray.Core;

internal sealed class SingleFlightCoordinator<T, TOperation>(
    string operationName, bool cancelWhenNoWaiters, Func<TOperation, bool, CancellationToken, Task<T>> run)
    where TOperation : Delegate
{
    private readonly object _gate = new();
    private ActiveOperation? _active;
    private TaskCompletionSource? _idleCompletion;

    public bool IsBusy
    {
        get
        {
            lock (_gate)
            {
                return _active is not null;
            }
        }
    }

    public Task WaitForIdleAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        Task idleTask;
        lock (_gate)
        {
            if (_active is null)
            {
                return Task.CompletedTask;
            }

            _idleCompletion ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            idleTask = _idleCompletion.Task;
        }

        return idleTask.WaitAsync(timeout, cancellationToken);
    }

    public Task<T> RequestAsync(bool target, TOperation operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();

        ActiveOperation active;
        ActiveOperation? retired = null;
        bool start = false;
        lock (_gate)
        {
            if (_active is not null)
            {
                if (cancelWhenNoWaiters && _active.WaiterCount == 0)
                {
                    retired = _active;
                    active = _active;
                }
                else if (_active.Target != target)
                {
                    return Task.FromException<T>(new OperationBusyException(operationName));
                }
                else
                {
                    active = _active;
                    active.WaiterCount++;
                }
            }
            else
            {
                active = new ActiveOperation(target, operation);
                _active = active;
                start = true;
                active.WaiterCount++;
            }
        }

        if (retired is not null)
        {
            return RetryAfterRetiredAsync(retired, target, operation, cancellationToken);
        }

        if (start)
        {
            _ = RunAsync(active);
        }

        return WaitForCallerAsync(active, cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "A canceled retired shared operation is deliberately ignored before starting the next caller's request.")]
    private async Task<T> RetryAfterRetiredAsync(
        ActiveOperation retired,
        bool target,
        TOperation operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await retired.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }

        return await RequestAsync(target, operation, cancellationToken).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1031",
        Justification = "The operation task captures arbitrary external failures and completes its own waiter.")]
    private async Task RunAsync(ActiveOperation active)
    {
        T? result = default;
        Exception? failure = null;
        try
        {
            result = await run(active.Operation, active.Target, active.Lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            TaskCompletionSource? idleCompletion = null;
            lock (_gate)
            {
                if (ReferenceEquals(_active, active))
                {
                    _active = null;
                    idleCompletion = _idleCompletion;
                    _idleCompletion = null;
                }
            }

            active.Lifetime.Dispose();
            idleCompletion?.TrySetResult();
        }

        OperationCompletion.Set(active.Completion, result, failure);
    }

    private async Task<T> WaitForCallerAsync(
        ActiveOperation active,
        CancellationToken cancellationToken)
    {
        try
        {
            return await active.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseWaiter(active);
        }
    }

    private void ReleaseWaiter(ActiveOperation active)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, active) || active.WaiterCount == 0)
            {
                return;
            }

            active.WaiterCount--;
            if (active.WaiterCount == 0 && cancelWhenNoWaiters)
            {
                _ = active.Lifetime.CancelAsync();
            }
        }
    }

    private sealed class ActiveOperation
    {
        public ActiveOperation(
            bool target,
            TOperation operation)
        {
            Target = target;
            Operation = operation;
            Lifetime = new CancellationTokenSource();
            Completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public bool Target { get; }

        public TOperation Operation { get; }

        public CancellationTokenSource Lifetime { get; }

        public TaskCompletionSource<T> Completion { get; }

        public int WaiterCount { get; set; }
    }
}
