namespace ClashTray.Core;

/// <summary>
/// Shares one in-flight operation for a keyed request. Duplicate callers can
/// stop waiting independently without canceling the shared external work.
/// </summary>
public sealed class SingleFlightOperation<T>
{
    private readonly SingleFlightCoordinator<T, Func<CancellationToken, Task<T>>> _shared;

    public SingleFlightOperation(string operationName, bool cancelWhenNoWaiters = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);
        _shared = new(operationName, cancelWhenNoWaiters, static (operation, _, token) => operation(token));
    }

    public bool IsBusy => _shared.IsBusy;

    public Task<T> RequestAsync(Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default) =>
        _shared.RequestAsync(true, operation, cancellationToken);
}
