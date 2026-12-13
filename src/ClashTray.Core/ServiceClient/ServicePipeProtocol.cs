using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed class ServicePipeProtocol
{
    private readonly JsonSerializerOptions _options = new(JsonSerializerDefaults.Web);

    internal static void ValidateRequest(ServiceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestId == Guid.Empty || request.ProtocolVersion != ServiceProtocol.CurrentVersion)
        { throw new ArgumentException("Service operations require an identity and the current protocol.", nameof(request)); }
    }

    internal string SerializeRequest(ServiceRequest request)
    {
        string requestJson = JsonSerializer.Serialize(request, _options);
        if (requestJson.Length > ServiceProtocol.MaximumRequestCharacters) { throw new InvalidDataException("Service request exceeded the size limit."); }
        return requestJson;
    }

    internal ServiceResponse DeserializeResponse(ServiceRequest request, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service returned no response.");
        }

        ServiceResponse response = JsonSerializer.Deserialize<ServiceResponse>(line, _options)
            ?? throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service returned an invalid response.");
        ValidateEnvelope(request, response, "请同步升级或重装 ClashTray 服务。");
        if (response.DispatchState != ServiceDispatchState.Completed)
        {
            throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service returned an incomplete dispatch state.");
        }

        return response;
    }

    internal static void ValidateResponse(ServiceRequest request, ServiceResponse response)
    {
        ValidateEnvelope(request, response, "请同步升级桌面程序与服务。");
        if (response.DispatchState != ServiceDispatchState.Completed || response.ErrorCode == ServiceErrorCode.RequestResultUnavailable)
        { throw ServiceRequestUnknownException.AfterDispatch(request, response.Error ?? "原请求结果已过期或服务实例已更换。"); }
    }

    private static void ValidateEnvelope(ServiceRequest request, ServiceResponse response, string guidance)
    {
        if (response.RequestId != request.RequestId)
        {
            throw ServiceRequestUnknownException.AfterDispatch(request, "ClashTray service returned a mismatched response.");
        }

        if (response.ProtocolVersion != ServiceProtocol.CurrentVersion)
        {
            throw new ServiceProtocolVersionMismatchException(
                $"ClashTray 服务协议版本不兼容：期望 {ServiceProtocol.CurrentVersion}，实际 {response.ProtocolVersion}。{guidance}",
                request.RequestId,
                response.ProtocolVersion);
        }
    }
}
