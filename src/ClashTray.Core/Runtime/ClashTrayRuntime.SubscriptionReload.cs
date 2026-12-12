using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

public sealed partial class ClashTrayRuntime
{
    private async Task<bool> TryReloadSubscriptionAsync(ConfigurationProfile profile, CancellationToken token)
    {
        if (profile.SubscriptionUri is null || !IsCoreHealthy() || _settings.TunEnabled
            || (_coreLifecycle.UsingServiceCore && _confirmedTunState != TunState.Off)
            || ActiveRuntimeBinding is not { ListenerPlanComplete: true, ListenerBindings: { } listeners } binding
            || _controllerSessions.Current is not { } session
            || session.Api.ControllerUri.Host != "127.0.0.1" || session.Api.ControllerUri.Port != binding.ControllerPort)
        {
            return false;
        }

        string directory = _paths.MihomoWorkingDirectory;
        string current = Path.Combine(directory, "active-config.yaml");
        if (!File.Exists(current)) { return false; }
        string candidate = Path.Combine(directory, $"reload-{Guid.NewGuid():N}.yaml");
        try
        {
            await RuntimeConfigBuilder.BuildForCoreStartAsync(profile.Path, candidate,
                _settings with { ControllerPort = binding.ControllerPort }, _paths.ExternalUiRoot, token).ConfigureAwait(false);
            if (!await RuntimeConfigBuilder.OnlyRoutingDataChangedAsync(current, candidate, token).ConfigureAwait(false))
            { return false; }
            MihomoEffectiveListenerPlan plan = await MihomoListenerPlanAnalyzer.AnalyzeEffectiveFileAsync(candidate, token).ConfigureAwait(false);
            if (!plan.IsComplete || !listeners.SequenceEqual(CoreStartupReadiness.CreateListenerBindings(binding.ControllerPort, plan)))
            { return false; }

            MihomoApiClient api = session.Api;
            CoreHealthObservation health = await _coreLifecycle.ObserveHealthAsync(api, binding, token).ConfigureAwait(false);
            if (health.TunEnabled != false || !ReferenceEquals(ActiveRuntimeBinding, binding)) { return false; }
            EnsureControllerCommand(api, session.Generation, EndpointCommand.ControlLocalCore, "热重载前控制器已切换，请重试。");
            using JsonDocument response = await api.PutAsync("/configs?force=true", new { path = candidate }, token).ConfigureAwait(false);
            EnsureControllerSession(api, session.Generation, "热重载期间控制器已切换，请重试。");
            using JsonDocument updated = await api.GetConfigurationAsync(false, token).ConfigureAwait(false);
            if (MihomoDataParser.ParseTunEnabled(updated) != false)
            { throw new InvalidOperationException("热重载后 TUN 状态异常。"); }
            if (health.Mode is { } mode && MihomoDataParser.ParseMode(updated) != mode)
            {
                using JsonDocument restored = await api.SetModeAsync(mode, token).ConfigureAwait(false);
            }
            InvalidateCoreHealth();
            await _logs.StopLogStreamAsync().ConfigureAwait(false);
            SetController(CreateApiClient());
            await RefreshCoreHealthWithRetryAsync(token).ConfigureAwait(false);
            if (!IsCoreHealthy() || !ReferenceEquals(ActiveRuntimeBinding, binding))
            { throw new InvalidOperationException("配置热重载后核心健康检查失败。"); }
            await AtomicFile.ReplaceAsync(candidate, current, token).ConfigureAwait(false);
            StartOptionalRefreshInBackground(_api);
            return true;
        }
        finally
        {
            File.Delete(candidate);
        }
    }
}
