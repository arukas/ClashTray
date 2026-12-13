using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.Extensions.Logging;

namespace ClashTray.Service;

internal sealed class ServiceRequestDispatcher(
    ServiceRequestLedger requests,
    Guid instanceId,
    ILogger logger,
    JsonSerializerOptions jsonOptions,
    Action<ServiceRequest>? executionObserved,
    Func<ServiceCommand, CancellationTokenSource> createTimeout,
    Func<ServiceRequest, CancellationToken, Task<ServiceResponse>> execute,
    Func<ServiceTunPayload, bool> isCurrentTarget,
    Func<string?, ServiceTunPayload> deserialize,
    ServiceRequestDispatcher.Reject failure,
    CancellationToken lifetime)
{
    internal delegate ServiceResponse Reject(ServiceRequest request, string error, CoreState? core = null,
        ServiceErrorCode errorCode = ServiceErrorCode.None);

    internal async Task<ServiceResponse> DispatchAsync(
        ServiceRequest request,
        CancellationToken callerCancellationToken)
    {
        if (request.ProtocolVersion != ServiceProtocol.CurrentVersion)
        {
            logger.LogWarning(
                "Rejected service request {RequestId}: unsupported protocol version {ProtocolVersion}.",
                request.RequestId,
                request.ProtocolVersion);
            return failure(
                request,
                $"不支持的 ClashTray 服务协议版本：{request.ProtocolVersion}。",
                null);
        }

        if (request.RequestId == Guid.Empty)
        {
            return failure(request, "服务请求必须提供非空操作 ID。", errorCode: ServiceErrorCode.RequestIdentityConflict);
        }

        if (request.ExpectedServiceInstanceId != Guid.Empty && request.ExpectedServiceInstanceId != instanceId)
        { return UnknownResult(request, "服务实例已更换，原请求结果无法确认。"); }

        RequestAdmission admission = requests.Admit(request, () => ClassifyRetention(request));
        switch (admission.Kind)
        {
            case RequestAdmissionKind.IdentityConflict:
                logger.LogWarning("Rejected service request {RequestId}: request ID reused with a different command.", request.RequestId);
                return failure(request, "服务请求 ID 已用于不同的命令，拒绝重复执行。", null, ServiceErrorCode.RequestIdentityConflict);
            case RequestAdmissionKind.ResultUnavailable:
                return UnknownResult(request, "原请求结果不存在或已过期；不会重新执行命令。");
            case RequestAdmissionKind.Saturated:
                logger.LogWarning("Rejected service request {RequestId}: request cache is saturated.", request.RequestId);
                return failure(request, "服务请求的有界结果保留配额已满，请稍后重试。", null, ServiceErrorCode.OperationBusy);
        }
        ServiceRequestLedger.Entry cached = admission.Entry!;
        if (admission.Kind == RequestAdmissionKind.Execute) { _ = ExecuteCachedRequestAsync(request, cached); }
        return await cached.Completion.Task.WaitAsync(callerCancellationToken).ConfigureAwait(false);
    }

    private RequestRetentionKind ClassifyRetention(ServiceRequest request)
    {
        if (request.Command == ServiceCommand.GetStatus) { return RequestRetentionKind.Observation; }
        // Stop can only stop this process manager's own child, including a
        // stopped child. Invalid TUN targets cannot consume the cleanup reserve.
        if (request.Command == ServiceCommand.StopCore) { return RequestRetentionKind.Cleanup; }
        if (request.Command == ServiceCommand.DisableTun)
        {
            try
            {
                ServiceTunPayload payload = deserialize(request.Payload);
                if (!payload.Enabled && isCurrentTarget(payload)) { return RequestRetentionKind.Cleanup; }
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                // Keep malformed requests in the ordinary quota. The original
                // handler reports their validation error through its cache.
            }
        }
        return RequestRetentionKind.Mutation;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Cached command execution converts any failure into a failure ServiceResponse so concurrent joiners always observe a completed result.")]
    private async Task ExecuteCachedRequestAsync(ServiceRequest request, ServiceRequestLedger.Entry cached)
    {
        CancellationToken operationToken = default;
        try
        {
            using CancellationTokenSource operationTimeout = createTimeout(request.Command);
            operationToken = operationTimeout.Token;
            executionObserved?.Invoke(request);
            ServiceResponse response = await execute(request, operationTimeout.Token)
                .ConfigureAwait(false);
            response = response with { ServiceInstanceId = instanceId };
            if (JsonSerializer.Serialize(response, jsonOptions).Length > ServiceProtocol.MaximumResponseCharacters)
            { response = UnknownResult(request, "服务响应超过大小限制，必须核对已确认状态。"); }
            requests.Complete(cached, response);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            requests.Cancel(cached, lifetime);
        }
        catch (OperationCanceledException exception) when (operationToken.IsCancellationRequested)
        {
            string detail = exception is ListenerReadinessCancelledException readinessCancelled
                ? $" {readinessCancelled.Diagnostic}" : string.Empty;
            requests.Complete(cached, failure(request, $"ClashTray 服务操作超过执行期限。{detail}",
                null, ServiceErrorCode.OperationTimedOut));
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                "Service command {Command} ({RequestId}) failed: {Error}",
                request.Command,
                request.RequestId,
                ErrorSanitizer.Sanitize(exception));
            requests.Complete(cached,
                failure(request, ErrorSanitizer.Sanitize(exception), null,
                    CoreStartFailure.ClassifyException(exception)));
        }
    }

    private ServiceResponse UnknownResult(ServiceRequest request, string error) =>
        failure(request, error, errorCode: ServiceErrorCode.RequestResultUnavailable) with
        { DispatchState = ServiceDispatchState.DispatchedAwaitingResult };
}
