using System.Net;
using ClashTray.Contracts;

namespace ClashTray.Core;

// Owns one complete local start transaction, including retries and cleanup.
// Runtime publishes only its confirmed result while retaining operation admission.
internal sealed class LocalCoreStartupTransaction(
    MihomoProcessManager process,
    Func<ICoreOwnershipObservationSource> ownership)
{
    public async Task<CoreRuntimeBinding?> StartAsync(CoreStartupPlan startup,
        HttpClient httpClient, Func<MihomoApiClient>? apiFactory, Action<Exception> cleanupFailure,
        CancellationToken cancellationToken)
    {
        bool started = false;
        bool confirmed = false;
        try
        {
            for (int attempt = 0; attempt < ControllerPortAllocator.MaximumStartAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int controllerPort = startup.LocalControllerPort;
                MihomoEffectiveListenerPlan plan = startup.Listeners;
                if (!await process.ValidateAsync(startup.LocalProcess, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }
                await process.StartAsync(startup.LocalProcess, cancellationToken).ConfigureAwait(false);
                started = true;
                LocalCoreProcessIdentity identity = process.CaptureRunningProcessIdentity()
                    ?? throw new InvalidOperationException("Mihomo 启动后立即退出，无法确认受管进程身份。");
                long generation = process.Generation;
                Guid instanceId = process.InstanceId;
                Func<bool> isCurrent = () => IsCurrent(identity, generation, instanceId);
                MihomoApiClient api = apiFactory?.Invoke() ?? new MihomoApiClient(httpClient,
                    new Uri($"http://127.0.0.1:{controllerPort}/"), string.Empty,
                    controllerOwnershipValidator: () => isCurrent() && WindowsListenerOwnerTable.IsOwnedBy(
                        IPAddress.Loopback, controllerPort, PortTransport.Tcp, identity));
                CoreRuntimeBinding binding;
                try
                {
                    binding = await CoreStartupReadiness.WaitAsync(
                        new(startup.Settings.ControllerPort, controllerPort, startup.Settings.HttpPort,
                            startup.Settings.SocksPort, startup.Settings.MixedPort, instanceId, process.OwnerInstanceId,
                            identity, generation, plan),
                        new(isCurrent,
                            () => WindowsListenerOwnerTable.InspectListener(IPAddress.Loopback, controllerPort, PortTransport.Tcp, identity),
                            token => api.GetConfigurationAsync(false, token),
                            () => ownership().CreateListenerSnapshot(identity, plan.AllBindings)),
                        TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (ServiceCommandException exception) when (exception.ErrorCode == ServiceErrorCode.ControllerOwnershipUnconfirmed
                    && attempt + 1 < ControllerPortAllocator.MaximumStartAttempts)
                {
                    await StopUnreadyAsync(cleanupFailure).ConfigureAwait(false);
                    started = false;
                    await startup.SelectLocalPortAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (!process.TryMarkReady(generation))
                { throw new InvalidOperationException("Mihomo 启动代际已变化，未提交运行状态。"); }
                confirmed = true;
                return binding;
            }
            throw new ServiceCommandException(ServiceErrorCode.ControllerOwnershipUnconfirmed,
                "Mihomo 控制器端口在预检后持续被占用，已达到 3 次启动上限。");
        }
        finally
        {
            if (started && !confirmed) { await StopUnreadyAsync(cleanupFailure).ConfigureAwait(false); }
        }
    }

    private bool IsCurrent(LocalCoreProcessIdentity identity, long generation, Guid instanceId)
    {
        try
        {
            return process.State is CoreState.Starting or CoreState.Running && process.Generation == generation
                && process.InstanceId == instanceId && process.CaptureRunningProcessIdentity() == identity;
        }
        catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or IOException) { return false; }
    }

    private async Task StopUnreadyAsync(Action<Exception> cleanupFailure)
    {
        try
        {
            if (process.State != CoreState.Stopped) { await process.StopAsync(CancellationToken.None).ConfigureAwait(false); }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException)
        { cleanupFailure(exception); }
    }
}
