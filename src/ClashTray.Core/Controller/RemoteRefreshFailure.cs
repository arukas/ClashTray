namespace ClashTray.Core;

internal sealed class RemoteRefreshFailure(Exception exception, MutationRefreshScope? scope)
{
    private readonly string _detail = ErrorSanitizer.Sanitize(exception);

    internal MihomoControllerSnapshotData Apply(MihomoControllerSnapshotData snapshot)
    {
        string message = $"远程 Controller 部分数据刷新失败：{_detail}";
        if (scope is ModeIntent or ProxySelectionIntent)
        {
            bool proxySelection = scope is ProxySelectionIntent;
            Dictionary<string, string> errors = snapshot.ResourceErrors is { } previousErrors
                ? new(previousErrors, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            string resource = proxySelection
                ? MihomoControllerSnapshotData.ProxyResource
                : MihomoControllerSnapshotData.ConfigurationResource;
            errors[resource] = _detail;
            snapshot = snapshot with
            {
                ResourceErrors = errors,
                FailedDemand = proxySelection ? snapshot.FailedDemand | ControllerDataDemand.Proxies : snapshot.FailedDemand
            };
        }
        else
        {
            snapshot = snapshot with { FailedDemand = ControllerDataDemand.All };
        }

        return snapshot with
        {
            Status = snapshot.Status with { ErrorMessage = message },
            ErrorMessage = message
        };
    }
}
