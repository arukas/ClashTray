using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal abstract record ServiceBindingAdmission
{
    private ServiceBindingAdmission() { }
    public abstract CoreRuntimeBinding RequireBinding();
    public sealed record Accepted(CoreRuntimeBinding Binding) : ServiceBindingAdmission
    {
        public override CoreRuntimeBinding RequireBinding() => Binding;
    }
    public sealed record Rejected(ServiceCommandException Error) : ServiceBindingAdmission
    {
        public override CoreRuntimeBinding RequireBinding() => throw Error;
    }
}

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
    public ServiceCommandException? BindingError => (Admission as ServiceBindingAdmission.Rejected)?.Error;

    public CoreRuntimeBinding? Binding => (Admission as ServiceBindingAdmission.Accepted)?.Binding;
}

// Observes a previously dispatched request only. It never starts a local core,
// changes a controller session or treats a missing reply as a failed dispatch.
internal sealed class ServiceCoreReconciler(LocalDeviceCoordinator device)
{
    public static ServiceBindingAdmission Admit(ServiceResponse response, int? preferredControllerPort = null)
    {
        RuntimeBindingValidationResult validation = RuntimeBindingValidator.Validate(response.RuntimeBinding);
        if (response.RuntimeBinding is not { } binding || !validation.IsValid)
        {
            return new ServiceBindingAdmission.Rejected(RuntimeBindingValidator.CreateAdmissionException(validation));
        }
        if (preferredControllerPort is int port && binding.PreferredControllerPort != port)
        {
            return new ServiceBindingAdmission.Rejected(new ServiceCommandException(ServiceErrorCode.RuntimeBindingInvalid,
                "ClashTray 服务返回的首选控制器端口与本次启动设置不一致。"));
        }
        return new ServiceBindingAdmission.Accepted(binding);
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
        CancellationToken lifetime,
        int? preferredControllerPort = null)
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

        ServiceBindingAdmission admission = Admit(status, preferredControllerPort);
        if (admission is ServiceBindingAdmission.Rejected rejected)
        {
            return new(
                ServiceCoreReconciliationStatus.InvalidBinding,
                status,
                admission,
                Message: rejected.Error.Message);
        }

        if (!hasController
            || currentBinding is null
            || !BindingMatches(currentBinding, admission.RequireBinding()))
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

    public async Task<ServiceStartDecision> ObserveDispatchedStartAsync(Exception startFailure, int preferredControllerPort, CancellationToken lifetime)
    {
        ServiceCoreReconciliation reconciliation = await ObserveAsync(
            hasController: false, currentBinding: null, lifetime, preferredControllerPort).ConfigureAwait(false);

        if (reconciliation.Response is { Core: CoreState.Running } status)
        {
            if (reconciliation.BindingError is { } error)
            {
                return new ServiceStartDecision.Reply(status with
                {
                    Succeeded = false, Error = error.Message, ErrorCode = error.ErrorCode,
                    DispatchState = ServiceDispatchState.DispatchedAwaitingResult
                });
            }
            return new ServiceStartDecision.Reply(status with { Succeeded = true, Error = null });
        }

        string detail = reconciliation.Response is { } response
            ? $"服务当前报告 {response.Core}"
            : $"状态查询失败：{ErrorSanitizer.Sanitize(reconciliation.ServiceFailure ?? startFailure)}";
        return new ServiceStartDecision.AwaitConfirmation(
            $"ClashTray 服务启动请求已发送，但结果尚未确认（{detail}）。程序将继续后台核对，并在退出时保守停止服务核心。");
    }
}
