using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    public async Task<CoreUpdateCheckResult> CheckForCoreUpdateAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _coreUpdateChecker.CheckAsync(FindCoreVersion(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TimeoutException or IOException)
        {
            _logs.AddApplicationLog(new LogEntry(
                DateTimeOffset.UtcNow,
                "ClashTray",
                "warning",
                $"检查核心更新失败：{ErrorSanitizer.Sanitize(exception)}"));
            _stateStore.Update(snapshot => snapshot with { Logs = _logs.Snapshot() });
            throw;
        }
    }
}
