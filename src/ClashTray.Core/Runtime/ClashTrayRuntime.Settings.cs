using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Settings application rolls back to the previously persisted settings on any failure, so the rollback must run regardless of failure type.")]
    public async Task UpdateSettingsAsync(AppSettingsPatch patch, bool reconcileStartup = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        using OperationGate.Lease operationLease = await _operationLock.AcquireAsync(cancellationToken);
        await RecoverPendingSettingsAsync(cancellationToken);
        AppSettings previousSettings = _settings;
        AppSettings settings = patch.Apply(previousSettings);
        ValidateSettings(settings);
        bool networkSettingsChanged = settings.AllowLan != previousSettings.AllowLan
            || settings.Ipv6 != previousSettings.Ipv6;
        bool coreRestartRequired = RequiresCoreRestart(previousSettings, settings);
        bool systemProxyBindingChanged = HasSystemProxyBindingChanged(previousSettings, settings);
        bool systemProxyPreferenceChanged = settings.SystemProxyEnabled != previousSettings.SystemProxyEnabled;
        bool subscriptionScheduleChanged = settings.SubscriptionRefreshHours != previousSettings.SubscriptionRefreshHours;
        bool coreWasRunning = IsCoreRunningForSettings();
        bool settingsSaved = false;
        bool restartStarted = false;
        StartupRegistrationChange? startupChange = null;
        try
        {
            if (reconcileStartup)
            {
                startupChange = _startupRegistration.Ensure(
                    settings.StartWithWindows,
                    ResolveStartupExecutablePath(settings.StartWithWindows));
            }

            await _settingsCommits.SavePreparedAsync(settings, cancellationToken);
            settingsSaved = true;
            _settings = settings;
            if (systemProxyPreferenceChanged)
            {
                Interlocked.Increment(ref _proxyIntentRevision);
            }

            if (systemProxyBindingChanged
                && _localDevice.SystemProxyState is SystemProxyState.On
                    or SystemProxyState.RestoreRequired
                    or SystemProxyState.Enabling)
            {
                await ReconcileSystemProxyAsync(coreRunning: false, operationLease, cancellationToken);
            }

            if (coreRestartRequired && coreWasRunning)
            {
                restartStarted = true;
                await RestartCoreCoreAsync(operationLease, cancellationToken);
                if (!IsCoreHealthy())
                {
                    throw new InvalidOperationException("运行中设置已保存，但核心重启健康检查失败。");
                }
            }
            else if (networkSettingsChanged && _api is not null)
            {
                await ApplyNetworkSettingsAsync(rollbackOnFailure: true, cancellationToken);
            }

            if (systemProxyBindingChanged)
            {
                await ReconcileSystemProxyAsync(
                    coreRunning: IsCoreHealthy(), operationLease,
                    cancellationToken);
            }

            _settingsCommits.CompletePrepared();
            if (subscriptionScheduleChanged)
            {
                _subscriptionScheduler.NotifyScheduleChanged();
            }

            Publish();
        }
        catch (Exception exception)
        {
            if (!settingsSaved)
            {
                // No side effect was admitted. Retain a recovery record if an
                // ambiguous storage failure needs to be reconciled next time.
                SettingsRestorationResult initialRestoration = await RestoreSettingsAfterOperationFailureAsync(previousSettings);
                Exception? startupRollbackException = null;
                if (startupChange is { Changed: true })
                {
                    try
                    {
                        _startupRegistration.Rollback(startupChange);
                    }
                    catch (Exception startupException)
                    {
                        startupRollbackException = startupException;
                    }
                }

                if (startupRollbackException is not null)
                {
                    throw new InvalidOperationException(
                        "设置保存失败，且 Windows 启动项回滚失败。",
                        new AggregateException(new Exception?[] { exception, initialRestoration.Failure, startupRollbackException }.OfType<Exception>()));
                }

                ThrowIfSettingsRecoveryIncomplete(exception);
                throw;
            }

            Exception? rollbackException = null;
            try
            {
                await RollbackSettingsChangeAsync(
                    previousSettings,
                    coreRestartRequired,
                    coreWasRunning,
                    networkSettingsChanged,
                    systemProxyBindingChanged,
                    restartStarted,
                    operationLease);
            }
            catch (Exception restoreException)
            {
                rollbackException = restoreException;
            }

            Exception? startupRollbackFailure = null;
            if (startupChange is { Changed: true })
            {
                try
                {
                    _startupRegistration.Rollback(startupChange);
                }
                catch (Exception restoreException)
                {
                    startupRollbackFailure = restoreException;
                }
            }

            Exception?[] rollbackFailures = [rollbackException, startupRollbackFailure];
            Exception[] failures = rollbackFailures.OfType<Exception>().ToArray();
            string message = failures.Length == 0
                ? "设置应用失败，已恢复旧设置。"
                : "设置应用失败，旧设置或核心状态恢复失败，请检查核心状态。";
            _stateStore.Update(snapshot => snapshot with
            {
                ErrorMessage = message,
                Logs = _logs.Snapshot()
            });
            Publish();

            if (failures.Length > 0)
            {
                throw new InvalidOperationException(
                    message,
                    new AggregateException(new[] { exception }.Concat(failures)));
            }

            throw;
        }
    }

    private async Task RollbackSettingsChangeAsync(
        AppSettings previousSettings,
        bool coreRestartRequired,
        bool coreWasRunning,
        bool networkSettingsChanged,
        bool systemProxyBindingChanged,
        bool restartStarted,
        OperationGate.Lease operationLease)
    {
        SettingsRestorationResult restoration = await RestoreSettingsAfterOperationFailureAsync(previousSettings);
        using CancellationTokenSource recoveryTimeout = new(TimeSpan.FromSeconds(30));
        try
        {

        if (restartStarted)
        {
            await RestartCoreCoreAsync(operationLease, recoveryTimeout.Token);
            if (coreWasRunning && !IsCoreHealthy())
            {
                throw new InvalidOperationException("旧设置已恢复，但核心未能恢复健康。");
            }
        }
        else if (networkSettingsChanged && _api is not null)
        {
            await ApplyProgramNetworkPreferencesAsync(recoveryTimeout.Token);
        }

        if (systemProxyBindingChanged)
        {
            await ReconcileSystemProxyAsync(
                coreRunning: IsCoreHealthy(), operationLease,
                recoveryTimeout.Token);
        }
        }
        catch (Exception exception) when (restoration.Failure is not null)
        {
            throw new InvalidOperationException("设置和核心恢复均未完成。", new AggregateException(restoration.Failure, exception));
        }
        if (restoration.Failure is not null) { throw new InvalidOperationException("设置恢复未完成。", restoration.Failure); }
    }

    private Task SaveSettingsForOperationAsync(AppSettings settings, CancellationToken cancellationToken) =>
        _settingsCommits.SavePreparedAsync(settings, cancellationToken);

    private Task<SettingsRestorationResult> RestoreSettingsAfterOperationFailureAsync(AppSettings settings) =>
        _settingsCommits.RestoreAsync(settings);

    private Task RecoverPendingSettingsAsync(CancellationToken cancellationToken, bool initializing = false) =>
        _settingsCommits.RecoverAsync(cancellationToken, initializing);

    private void ThrowIfSettingsRecoveryIncomplete(Exception original) => _settingsCommits.ThrowIfIncomplete(original);

    private bool IsCoreRunningForSettings() =>
        Snapshot.Core.State == CoreState.Running
        || _api is not null
        || _coreLifecycle.UsingServiceCore;

    private static bool RequiresCoreRestart(AppSettings previous, AppSettings next) =>
        previous.HttpPort != next.HttpPort
        || previous.SocksPort != next.SocksPort
        || previous.MixedPort != next.MixedPort
        || previous.ControllerPort != next.ControllerPort
        || previous.ControllerPortConflictPolicy != next.ControllerPortConflictPolicy
        || previous.TcpConcurrent != next.TcpConcurrent
        || !string.Equals(previous.TunStack, next.TunStack, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(previous.LogLevel, next.LogLevel, StringComparison.OrdinalIgnoreCase);

    private static bool HasSystemProxyBindingChanged(AppSettings previous, AppSettings next) =>
        previous.MixedPort != next.MixedPort
        || !string.Equals(previous.BypassList, next.BypassList, StringComparison.Ordinal);

    private static void ValidateSettings(AppSettings settings)
        => SettingsValidator.Validate(settings);

    private static string? ResolveStartupExecutablePath(bool required)
    {
        string? path = Environment.ProcessPath;
        bool valid = !string.IsNullOrWhiteSpace(path)
            && Path.IsPathFullyQualified(path)
            && File.Exists(path)
            && string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
        if (valid)
        {
            return Path.GetFullPath(path!);
        }

        if (required)
        {
            throw new InvalidOperationException(
                "无法确定 ClashTray 的真实可执行文件路径，未修改 Windows 启动项。请从已安装目录启动应用。");
        }

        return null;
    }
}
