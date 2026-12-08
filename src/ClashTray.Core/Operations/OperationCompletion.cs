namespace ClashTray.Core;

internal static class OperationCompletion
{
    internal static void Set<T>(TaskCompletionSource<T> completion, T? result, Exception? failure)
    {
        if (failure is OperationCanceledException canceled)
        {
            completion.TrySetCanceled(canceled.CancellationToken.CanBeCanceled
                ? canceled.CancellationToken
                : new CancellationToken(canceled: true));
        }
        else if (failure is not null)
        {
            completion.TrySetException(failure);
        }
        else
        {
            completion.TrySetResult(result!);
        }
    }
}
