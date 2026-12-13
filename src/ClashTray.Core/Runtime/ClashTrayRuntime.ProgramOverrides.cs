using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    private async Task ApplyProgramOverridesWithLeaseAsync(
        bool coreRunning,
        CancellationToken cancellationToken)
    {
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await ApplyProgramOverridesAsync(coreRunning, operationLease, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyProgramOverridesAsync(
        bool coreRunning,
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        await ApplyControllerProgramOverridesAsync(coreRunning, operationLease, cancellationToken);
        await ApplyLocalDeviceProgramOverridesAsync(coreRunning, operationLease, cancellationToken);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Program overrides are best-effort; a failing override must not fail the core lifecycle operation that triggered it.")]
    private async Task ApplyControllerProgramOverridesAsync(
        bool coreRunning,
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        if (!coreRunning || _api is null)
        {
            return;
        }

        await ApplyNetworkSettingsAsync(rollbackOnFailure: false, cancellationToken);

        try
        {
            await ApplyProgramTunPreferenceAsync(operationLease, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogControllerFailure("程序 TUN 设置覆盖", "/configs", exception, 0);
            _stateStore.Update(snapshot => snapshot with
            {
                ErrorMessage = $"程序 TUN 设置应用失败：{ErrorSanitizer.Sanitize(exception)}",
                Logs = _logs.Snapshot()
            });
            Publish();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Program overrides are best-effort; a failing override must not fail the core lifecycle operation that triggered it.")]
    private async Task ApplyNetworkSettingsAsync(bool rollbackOnFailure, CancellationToken cancellationToken)
    {
        try
        {
            await ApplyProgramNetworkPreferencesAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            LogControllerFailure("程序局域网/IPv6 设置覆盖", "/configs", exception, 0);
            _stateStore.Update(snapshot => snapshot with
            {
                ErrorMessage = $"程序局域网/IPv6 设置应用失败：{ErrorSanitizer.Sanitize(exception)}",
                Logs = _logs.Snapshot()
            });
            if (rollbackOnFailure)
            {
                throw new InvalidOperationException("运行中网络设置应用失败，正在恢复旧设置。", exception);
            }

            Publish();
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Program overrides are best-effort; a failing override must not fail the core lifecycle operation that triggered it.")]
    private async Task ApplyLocalDeviceProgramOverridesAsync(
        bool coreRunning,
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        try
        {
            await ReconcileSystemProxyAsync(coreRunning, operationLease, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logs.AddApplicationLog(new LogEntry(DateTimeOffset.UtcNow, "ClashTray", "error", $"程序系统代理设置应用失败：{ErrorSanitizer.Sanitize(exception)}"));
            _stateStore.Update(snapshot => snapshot with
            {
                SystemProxy = _localDevice.SystemProxyState,
                ErrorMessage = $"程序系统代理设置应用失败：{ErrorSanitizer.Sanitize(exception)}",
                Logs = _logs.Snapshot()
            });
            Publish();
        }
    }

    private MihomoApiClient? GetSettingsController(string setting)
    {
        MihomoControllerSession? session = _controllerSessions.Current;
        if (session is null)
        {
            return null;
        }

        MihomoApiClient api = session.Api;
        EnsureControllerCommand(
            api,
            session.Generation,
            EndpointCommand.ControlLocalCore,
            $"{setting} 设置期间核心会话已切换，请重试。");
        return api;
    }

    private async Task ApplyProgramNetworkPreferencesAsync(CancellationToken cancellationToken)
    {
        MihomoApiClient? api = GetSettingsController("程序局域网/IPv6");
        if (api is null)
        {
            return;
        }


        using JsonDocument configuration = await api.GetConfigurationAsync(force: false, cancellationToken);
        bool? currentAllowLan = MihomoDataParser.ParseAllowLan(configuration);
        bool? currentIpv6 = MihomoDataParser.ParseIpv6(configuration);
        if (currentAllowLan is bool currentAllowLanValue
            && currentAllowLanValue == _settings.AllowLan
            && currentIpv6 is bool currentIpv6Value
            && currentIpv6Value == _settings.Ipv6)
        {
            return;
        }

        try
        {
            using JsonDocument response = await api.SetNetworkSettingsAsync(
                _settings.AllowLan,
                _settings.Ipv6,
                cancellationToken);
            if (!await ConfirmNetworkSettingsAsync(
                    api,
                    _settings.AllowLan,
                    _settings.Ipv6,
                    cancellationToken))
            {
                throw new InvalidOperationException("Mihomo 未确认程序局域网/IPv6 设置。");
            }
        }
        catch
        {
            if (!await TryRestoreNetworkSettingsAsync(api, currentAllowLan, currentIpv6))
            {
                _logs.AddApplicationLog(new LogEntry(
                    DateTimeOffset.UtcNow,
                    "ClashTray",
                    "error",
                    "程序局域网/IPv6 设置应用失败，且无法恢复核心原始设置。"));
            }

            throw;
        }
    }

    private async Task ApplyProgramTunPreferenceAsync(
        OperationGate.Lease operationLease,
        CancellationToken cancellationToken)
    {
        if (!_coreLifecycle.UsingServiceCore)
        {
            _confirmedTunState = TunState.Unavailable;
            if (Snapshot.Tun != TunState.Unavailable)
            {
                _stateStore.Update(snapshot => snapshot with { Tun = TunState.Unavailable });
                Publish();
            }

            return;
        }

        MihomoApiClient? api = GetSettingsController("程序 TUN");
        if (api is null)
        {
            return;
        }


        using JsonDocument configuration = await api.GetConfigurationAsync(force: false, cancellationToken);
        bool? current = MihomoDataParser.ParseTunEnabled(configuration);
        if (current is not bool currentValue)
        {
            return;
        }

        TunState expectedConfirmedState = currentValue ? TunState.On : TunState.Off;
        bool desiredTun = _settings.TunEnabled && !_settingsCommits.IsTunDisableRequested;
        if (desiredTun && _settingsCommits.Failure is not null) { return; }
        if (currentValue == desiredTun
            && _confirmedTunState == expectedConfirmedState)
        {
            _confirmedTunState = currentValue ? TunState.On : TunState.Off;
            if (!currentValue && ReferenceEquals(_api, api) && Snapshot.Tun is not (TunState.Enabling or TunState.Disabling))
            {
                _stateStore.Update(snapshot => snapshot with { Tun = TunState.Off });
                Publish();
            }

            return;
        }

        // TUN writes belong exclusively to the service. The desktop process
        // may observe /configs here, but it never PATCHes the controller.
        await RequestTunOperationAsync(
                desiredTun,
                persistPreference: false,
                operationLease: operationLease,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ReconcileSystemProxyAsync(bool coreRunning, OperationGate.Lease operationLease, CancellationToken cancellationToken)
    {
        bool listenerConfirmed = TryGetConfirmedMixedPort(out int confirmedMixedPort);
        bool desiredProxy = _settings.SystemProxyEnabled && !_settingsCommits.IsProxyDisableRequested;
        string? listenerError = desiredProxy && coreRunning && !listenerConfirmed
            ? SystemProxyListenerUnavailableMessage
            : null;
        if (desiredProxy
            && coreRunning
            && listenerConfirmed)
        {
            if (_settingsCommits.Failure is null && _localDevice.SystemProxyState is (SystemProxyState.Off or SystemProxyState.Failed))
            {
                if (!await CommitSystemProxyEnableAsync(operationLease, confirmedMixedPort, cancellationToken)) { return; }
            }
        }
        else
        {
            SystemProxyState detectedState = _localDevice.DetectSystemProxyState();
            if (detectedState is SystemProxyState.On
                or SystemProxyState.RestoreRequired
                or SystemProxyState.Enabling)
            {
                await _localDevice.DisableSystemProxyAsync(cancellationToken);
                Interlocked.Increment(ref _proxyOwnershipRevision);
            }
        }

        SystemProxyState state = _localDevice.SystemProxyState;
        if (Snapshot.SystemProxy != state
            || listenerError is not null && Snapshot.ErrorMessage != listenerError
            || listenerError is null && Snapshot.ErrorMessage == SystemProxyListenerUnavailableMessage)
        {
            _stateStore.Update(snapshot => snapshot with
            {
                SystemProxy = state,
                ErrorMessage = listenerError ?? (snapshot.ErrorMessage == SystemProxyListenerUnavailableMessage
                    ? null : snapshot.ErrorMessage)
            });
            Publish();
        }
    }

    private static async Task<bool> ConfirmNetworkSettingsAsync(
        MihomoApiClient api,
        bool? expectedAllowLan,
        bool? expectedIpv6,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using JsonDocument configuration = await api.GetConfigurationAsync(force: false, cancellationToken);
            bool? allowLan = MihomoDataParser.ParseAllowLan(configuration);
            bool? ipv6 = MihomoDataParser.ParseIpv6(configuration);
            bool allowLanMatches = !expectedAllowLan.HasValue
                || allowLan is bool allowLanValue && allowLanValue == expectedAllowLan.Value;
            bool ipv6Matches = !expectedIpv6.HasValue
                || ipv6 is bool ipv6Value && ipv6Value == expectedIpv6.Value;
            if (allowLanMatches && ipv6Matches)
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }

        return false;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Network restore is a safety net that reports success through its return value; it must never throw into the recovery path.")]
    private static async Task<bool> TryRestoreNetworkSettingsAsync(
        MihomoApiClient api,
        bool? allowLan,
        bool? ipv6)
    {
        if (!allowLan.HasValue && !ipv6.HasValue)
        {
            return true;
        }

        using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            using JsonDocument response = await api.SetNetworkSettingsAsync(allowLan, ipv6, timeout.Token);
            return await ConfirmNetworkSettingsAsync(api, allowLan, ipv6, timeout.Token);
        }
        catch
        {
            return false;
        }
    }
}
