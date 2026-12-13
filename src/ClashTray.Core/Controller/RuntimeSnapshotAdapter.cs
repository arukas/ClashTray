using ClashTray.Contracts;

namespace ClashTray.Core;

public static class RuntimeSnapshotAdapter
{
    public static RuntimeSnapshot ToRuntimeSnapshot(
        AppSnapshot snapshot,
        NetworkSwitchStatus? networkSwitch = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        ControllerSessionSnapshot controller = snapshot.ActiveController;
        CoreStatus core = controller.Status ?? CreateFallbackCoreStatus(controller);
        string? error = controller.ErrorMessage
            ?? snapshot.LocalDevice.ErrorMessage
            ?? snapshot.ErrorMessage;
        if (!string.Equals(core.ErrorMessage, error, StringComparison.Ordinal))
        {
            core = core with { ErrorMessage = error };
        }

        return new RuntimeSnapshot(
            core,
            snapshot.LocalDevice.SystemProxy,
            snapshot.LocalDevice.Tun,
            snapshot.LocalDevice.Subscription,
            snapshot.LocalDevice.Configurations,
            controller.ProxyGroups,
            controller.ProxyNodes,
            controller.Connections,
            controller.Rules,
            controller.Providers,
            controller.RuleProviders,
            controller.Logs,
            error,
            networkSwitch ?? snapshot.LocalDevice.NetworkSwitch,
            controller.ConnectionsSummary,
            controller.RulesSummary,
            snapshot.LocalDevice.SubscriptionSchedules);
    }

    public static AppSnapshot ToAppSnapshot(
        RuntimeSnapshot snapshot,
        AppSettings settings,
        long controllerGeneration = 0,
        DateTimeOffset? lastConfirmedAt = null,
        IReadOnlyList<EndpointDescriptor>? endpoints = null,
        int? localControllerPort = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);

        SnapshotEndpointCatalog catalog = SnapshotEndpointCatalog.Create(localControllerPort ?? settings.ControllerPort, endpoints ?? []);
        return ProjectCatalog(snapshot, settings, catalog, controllerGeneration, lastConfirmedAt);
    }

    internal static AppSnapshot ProjectCatalog(RuntimeSnapshot snapshot, AppSettings settings,
        SnapshotEndpointCatalog catalog, long controllerGeneration, DateTimeOffset? lastConfirmedAt = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        EndpointSessionState sessionState = snapshot.Core.State switch
        {
            CoreState.Validating or CoreState.Starting or CoreState.Restarting => EndpointSessionState.Connecting,
            CoreState.Stopping => EndpointSessionState.Reconnecting,
            CoreState.Running => EndpointSessionState.Connected,
            _ => EndpointSessionState.Disconnected
        };

        LocalDeviceSnapshot localDevice = new(
            snapshot.Core.State,
            snapshot.Core.Version,
            settings.ActiveConfigurationId,
            snapshot.Core.ConfigurationName
                ?? snapshot.Configurations.FirstOrDefault(configuration => configuration.IsActive)?.Name,
            snapshot.Configurations,
            snapshot.SystemProxy,
            snapshot.Tun,
            snapshot.Subscription,
            settings.SystemProxyEnabled,
            settings.TunEnabled,
            snapshot.ErrorMessage ?? snapshot.Core.ErrorMessage,
            snapshot.NetworkSwitch,
            snapshot.SubscriptionSchedules);

        ControllerSessionSnapshot controller = new(
            catalog.Local,
            sessionState,
            controllerGeneration,
            lastConfirmedAt,
            snapshot.Core,
            snapshot.ProxyGroups,
            snapshot.ProxyNodes,
            snapshot.Connections,
            snapshot.Rules,
            snapshot.Providers,
            snapshot.RuleProviders,
            snapshot.Logs,
            EndpointCapabilityDefaults.Local,
            snapshot.ErrorMessage ?? snapshot.Core.ErrorMessage,
            ConnectionsSummary: snapshot.ConnectionsSummary,
            RulesSummary: snapshot.RulesSummary);

        return new AppSnapshot(
            localDevice,
            controller,
            catalog,
            settings.Language,
            settings.Theme,
            snapshot.ErrorMessage);
    }

    private static CoreStatus CreateFallbackCoreStatus(ControllerSessionSnapshot controller)
    {
        CoreState state = controller.State switch
        {
            EndpointSessionState.Connected => CoreState.Running,
            EndpointSessionState.Connecting => CoreState.Starting,
            EndpointSessionState.Reconnecting => CoreState.Restarting,
            EndpointSessionState.AuthenticationFailed
                or EndpointSessionState.CertificateFailed
                or EndpointSessionState.Incompatible
                or EndpointSessionState.Failed => CoreState.Failed,
            _ => CoreState.Stopped
        };

        return MihomoControllerSnapshotData.InitialStatus(state, error: controller.ErrorMessage);
    }
}
