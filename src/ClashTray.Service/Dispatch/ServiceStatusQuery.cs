using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.Service;

internal sealed class ServiceStatusQuery(
    ServiceCoreLifecycle core,
    ControllerTunTransactionBackend tun,
    ITunNetworkHealthProbe healthProbe,
    Func<ServiceRequest, ServiceResponse> success,
    ServiceRequestDispatcher.Reject failure)
{
    internal static readonly TimeSpan StatusQueryTimeout = TimeSpan.FromSeconds(2);

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed TUN status probe degrades to a bounded failure response; status queries must never throw across the IPC boundary.")]
    internal async Task<ServiceResponse> GetStatusAsync(ServiceRequest request, CancellationToken cancellationToken)
    {
        if (core.ProcessManager.State != CoreState.Running)
        {
            if (tun.State is not TunState.Off and not TunState.Unavailable)
            {
                return failure(request, "TUN 状态无法确认。为避免影响网络，未继续重试；请检查服务和诊断日志。", core.ProcessManager.State);
            }

            return success(request);
        }

        if (core.Api is null || core.ActiveCore is null || core.RuntimeBinding is null || core.ProcessIdentity is null)
        {
            return failure(
                request,
                "服务无法恢复经过确认的 Mihomo 运行绑定。",
                CoreState.Running,
                ServiceErrorCode.ControllerOwnershipUnconfirmed);
        }

        if (!core.IsRuntimeBindingOwned(core.RuntimeBinding, core.ProcessIdentity))
        {
            return failure(
                request,
                "无法确认控制器端口属于当前受管 Mihomo 核心；已阻止控制器请求。",
                CoreState.Running,
                ServiceErrorCode.ControllerOwnershipUnconfirmed);
        }

        if (tun.State is TunState.Enabling or TunState.Disabling)
        {
            return success(request);
        }

        using CancellationTokenSource timeout = ServiceRuntimeController.CreateTimeout(StatusQueryTimeout, cancellationToken);
        try
        {
            using JsonDocument document = await core.Api.GetConfigurationAsync(force: false, timeout.Token);
            if (!ServiceCoreLifecycle.TryValidateReadyListeners(
                document,
                core.ActiveCore,
                out MihomoListenerPorts statusPorts,
                out ServiceErrorCode listenerError,
                out string? listenerMessage))
            {
                return failure(request, listenerMessage ?? "Mihomo 监听状态无法确认。", CoreState.Running, listenerError);
            }

            if (!ServiceCoreLifecycle.AreRuntimePortsMatch(core.RuntimeBinding, statusPorts))
            {
                return failure(
                    request,
                    "Mihomo 运行端口与已确认的有效监听绑定不一致。",
                    CoreState.Running,
                    ServiceErrorCode.ProxyPortConflict);
            }

            bool? value = MihomoDataParser.ParseTunEnabled(document);
            if (value is not bool enabled)
            {
                return failure(request, "无法从 Mihomo 控制器确认 TUN 状态。", CoreState.Running);
            }

            MihomoTunConfiguration configuration = MihomoDataParser.ParseTunConfiguration(document);
            if (!enabled)
            {
                TunNetworkHealth disabledHealth = await healthProbe.ProbeAsync(
                    configuration,
                    TunNetworkExpectation.Disabled,
                    timeout.Token).ConfigureAwait(false);
                if (!disabledHealth.MeetsDisabled)
                {
                    return failure(
                        request,
                        "TUN 状态无法确认。为避免影响网络，未继续重试；请检查服务和诊断日志。",
                        CoreState.Running);
                }

                return success(request);
            }

            lock (tun.LogGate)
            {
                if (tun.HasUnconfirmedListenerError)
                {
                    return failure(
                        request,
                        "TUN 状态无法确认。为避免影响网络，未继续重试；请检查服务和诊断日志。",
                        CoreState.Running);
                }
            }

            if (tun.State != TunState.On)
            {
                return failure(
                    request,
                    "TUN 状态无法确认。为避免影响网络，未继续重试；请检查服务和诊断日志。",
                    CoreState.Running);
            }

            TunNetworkHealth enabledHealth = await healthProbe.ProbeAsync(
                configuration,
                TunNetworkExpectation.Enabled,
                timeout.Token).ConfigureAwait(false);
            if (!enabledHealth.MeetsEnabled)
            {
                return failure(
                    request,
                    "TUN 状态无法确认。为避免影响网络，未继续重试；请检查服务和诊断日志。",
                    CoreState.Running);
            }

            return success(request);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return failure(request, "查询 Mihomo TUN 状态超时，状态暂时无法确认。", CoreState.Running);
        }
        catch (Exception exception)
        {
            return failure(request, $"查询 Mihomo TUN 状态失败，状态暂时无法确认：{DescribeControllerError(exception)}", CoreState.Running);
        }
    }

    private static string DescribeControllerError(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } statusCode } => $"HTTP {(int)statusCode}",
        MihomoStreamException streamException => $"{streamException.Path} {streamException.Kind}",
        TimeoutException => "超时",
        _ => exception.GetType().Name
    };
}
