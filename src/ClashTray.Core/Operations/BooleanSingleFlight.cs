namespace ClashTray.Core;

/// <summary>
/// Coalesces repeated requests for one boolean target. The accepted system
/// operation owns an internal lifetime token; a caller token only controls
/// that caller's wait. An opposite target is rejected immediately and is never
/// queued behind the active operation.
/// </summary>
public sealed class BooleanSingleFlight<T>
{
    private readonly SingleFlightCoordinator<T, Func<bool, CancellationToken, Task<T>>> _shared;

    public BooleanSingleFlight(string operationName, bool cancelWhenNoWaiters = true)
    {
        _shared = new(string.IsNullOrWhiteSpace(operationName) ? "目标" : operationName, cancelWhenNoWaiters,
            static (operation, target, token) => operation(target, token));
    }

    public bool IsBusy => _shared.IsBusy;

    public Task WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
        _shared.WaitForIdleAsync(timeout, cancellationToken);

    public Task<T> RequestAsync(bool target, Func<bool, CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default) =>
        _shared.RequestAsync(target, operation, cancellationToken);
}
