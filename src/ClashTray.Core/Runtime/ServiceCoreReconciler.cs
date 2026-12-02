using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record ServiceBindingAdmission(CoreRuntimeBinding? Binding, ServiceCommandException? Error);

internal enum ServiceCoreReconciliationStatus
{
    ServiceUnavailable,
    CoreNotRunning,
    CoreRunning,
    ReattachRequired,
    InvalidBinding
}

internal sealed record ServiceCoreReconciliation(
    ServiceCoreReconciliationStatus Status,
    ServiceResponse? Response = null,
    ServiceBindingAdmission? Admission = null,
    Exception? ServiceFailure = null,
    string? Message = null)
{
    public ServiceCommandException? BindingError => Admission?.Error;

    public CoreRuntimeBinding? Binding => Admission?.Binding;
}

internal sealed record ServiceStartReconciliation(ServiceResponse? Status, ServiceCommandException? BindingError, string? PendingMessage);

// Observes a previously dispatched request only. It never starts a local core,
// changes a controller session or treats a missing reply as a failed dispatch.
internal sealed class ServiceCoreReconciler(LocalDeviceCoordinator device)
{
    public static ServiceBindingAdmission Admit(ServiceResponse response)
    {
        RuntimeBindingValidationResult validation = RuntimeBindingValidator.Validate(response.RuntimeBinding);
        return response.RuntimeBinding is not null && validation.IsValid
            ? new(response.RuntimeBinding, null)
            : new(null, RuntimeBindingValidator.CreateAdmissionException(validation));
    }

    /// <summary>
    /// Queries the service and converts every observable outcome into one typed
    /// result. Only the caller decides how to enter the operation gate, replace
    /// a controller session, update TUN state or revoke the system proxy.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed status observation is a typed unavailable result; the caller retains ownership and retries with backoff.")]
    public async Task<ServiceCoreReconciliation> ObserveAsync(
        bool hasController,
        CoreRuntimeBinding? currentBinding,
        CancellationToken lifetime)
    {
        ServiceResponse? status;
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            status = await device.GetStatusAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new(
                ServiceCoreReconciliationStatus.ServiceUnavailable,
                ServiceFailure: exception,
                Message: ErrorSanitizer.Sanitize(exception));
        }

        if (status is null)
        {
            return new(
                ServiceCoreReconciliationStatus.ServiceUnavailable,
                Message: "ClashTray 服务未返回状态。");
        }

        if (status.Core != CoreState.Running)
        {
            return new(ServiceCoreReconciliationStatus.CoreNotRunning, status);
        }

        ServiceBindingAdmission admission = Admit(status);
        if (admission.Error is { } error)
        {
            return new(
                ServiceCoreReconciliationStatus.InvalidBinding,
                status,
                admission,
                Message: error.Message);
        }

        if (!hasController
            || currentBinding is null
            || !BindingMatches(currentBinding, admission.Binding!))
        {
            return new(ServiceCoreReconciliationStatus.ReattachRequired, status, admission);
        }

        return new(ServiceCoreReconciliationStatus.CoreRunning, status, admission);
    }

    internal static bool BindingMatches(CoreRuntimeBinding current, CoreRuntimeBinding observed) =>
        current.ControllerPort == observed.ControllerPort
        && current.InstanceId == observed.InstanceId
        && current.OwnerInstanceId == observed.OwnerInstanceId
        && current.ProcessId == observed.ProcessId
        && current.ProcessStartedUtcTicks == observed.ProcessStartedUtcTicks
        && current.ProcessGeneration == observed.ProcessGeneration
        && current.ControllerReady == observed.ControllerReady
        && current.HttpPort == observed.HttpPort
        && current.SocksPort == observed.SocksPort
        && current.MixedPort == observed.MixedPort
        && current.HttpReady == observed.HttpReady
        && current.SocksReady == observed.SocksReady
        && current.MixedReady == observed.MixedReady;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A bounded observation refines an already dispatched start; unavailable evidence must retain unknown ownership rather than permit local fallback.")]
    public async Task<ServiceStartReconciliation> ObserveDispatchedStartAsync(Exception startFailure, CancellationToken lifetime)
    {
        ServiceCoreReconciliation reconciliation;
        try
        {
            reconciliation = await ObserveAsync(
                    hasController: false,
                    currentBinding: null,
                    lifetime)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            throw;
        }

        if (reconciliation.Response is { Core: CoreState.Running } status)
        {
            if (reconciliation.BindingError is { } error)
            {
                return new(status with
                {
                    Succeeded = false, Error = error.Message, ErrorCode = error.ErrorCode,
                    DispatchState = ServiceDispatchState.DispatchedAwaitingResult
                }, error, null);
            }
            return new(status with { Succeeded = true, Error = null }, null, null);
        }

        string detail = reconciliation.Response is { } response
            ? $"服务当前报告 {response.Core}"
            : $"状态查询失败：{ErrorSanitizer.Sanitize(reconciliation.ServiceFailure ?? startFailure)}";
        return new(null, null,
            $"ClashTray 服务启动请求已发送，但结果尚未确认（{detail}）。程序将继续后台核对，并在退出时保守停止服务核心。");
    }
}
