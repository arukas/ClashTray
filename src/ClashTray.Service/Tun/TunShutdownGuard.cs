using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.Service;

internal readonly record struct TunShutdownResult(
    bool Succeeded,
    TunState State,
    string? Error);

/// <summary>
/// Confirms that Mihomo no longer owns the TUN path before its process is stopped.
/// A missing or unconfirmed state is treated as unsafe to stop so a restart cannot
/// tear down the process while leaving the machine in an unknown routing state.
/// </summary>
internal static class TunShutdownGuard
{
    private static readonly TimeSpan TransitionTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(350);
    private const int StableSamples = 2;

    public static async Task<TunShutdownResult> EnsureDisabledAsync(
        MihomoApiClient api,
        CancellationToken cancellationToken)
        => await EnsureDisabledAsync(
            api,
            new WindowsTunNetworkHealthProbe(),
            cancellationToken).ConfigureAwait(false);

    public static async Task<TunShutdownResult> EnsureDisabledAsync(
        MihomoApiClient api,
        ITunNetworkHealthProbe healthProbe,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(healthProbe);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TransitionTimeout);

        string reason = "读取核心配置超时";
        try
        {
            using JsonDocument initialConfiguration = await api.GetConfigurationAsync(force: false, timeout.Token);
            bool? current = MihomoDataParser.ParseTunEnabled(initialConfiguration);
            if (current is not bool currentValue)
            {
                return Failed("停止核心前无法确认 TUN 状态，核心保持运行。");
            }

            if (currentValue)
            {
                reason = "等待核心关闭 TUN";
                using JsonDocument response = await api.SetTunAsync(false, timeout.Token);
            }

            int stableSamples = 0;
            reason = "等待首次状态确认";
            while (true)
            {
                using JsonDocument document = await api.GetConfigurationAsync(force: false, timeout.Token);
                bool? enabled = MihomoDataParser.ParseTunEnabled(document);
                TunNetworkHealth health = await healthProbe.ProbeAsync(
                    MihomoDataParser.ParseTunConfiguration(document), TunNetworkExpectation.Disabled, timeout.Token).ConfigureAwait(false);
                stableSamples = enabled is false && health.MeetsDisabled ? stableSamples + 1 : 0;
                if (stableSamples >= StableSamples) { return new(true, TunState.Off, null); }
                reason = DescribePendingState(enabled, health);
                await Task.Delay(PollInterval, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failed($"关闭 TUN 超时（{reason}），核心保持运行。请检查 TUN 状态后重试。");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or JsonException or IOException or InvalidOperationException)
        {
            return Failed($"确认 TUN 关闭失败（{exception.GetType().Name}），核心保持运行。请检查控制器连接后重试。");
        }
    }

    private static TunShutdownResult Failed(string error) => new(false, TunState.Unknown, error);

    private static string DescribePendingState(bool? enabled, TunNetworkHealth health) => (enabled, health) switch
    {
        (true, _) => "核心仍报告 TUN 已开启",
        (null, _) => "核心未返回 TUN 状态",
        (_, { RouteStateKnown: false }) => "无法确认 Windows 路由状态",
        (_, { ProbeSucceeded: false }) => "Windows 网卡状态读取失败",
        (_, { HasActiveRoute: true }) => "TUN 路由仍在使用",
        (_, { MeetsDisabled: true }) => "等待第二次稳定确认",
        (_, { HasValidAddress: true, HasActiveDns: true }) => "TUN 地址和 DNS 尚未释放",
        (_, { HasActiveDns: true }) => "TUN DNS 尚未释放",
        _ => "TUN 地址尚未释放"
    };
}
