namespace ClashTray.Core;

internal sealed record RuntimeEnvironmentDependencies(
    AppPaths Paths,
    IStartupRegistration Startup,
    IServicePipeClient Service,
    ISettingsStore Settings,
    ISystemProxyController SystemProxy,
    ICoreOwnershipObservationSource Ownership)
{
    public static RuntimeEnvironmentDependencies Production(AppPaths paths) => new(paths,
        new StartupManager(), new ServicePipeClient(), new SettingsStore(paths), new SystemProxyManager(paths), new WindowsCoreOwnershipObservationSource());

    public static RuntimeEnvironmentDependencies Isolated(AppPaths paths) => new(paths,
        new StartupManager(new InMemoryStartupRegistry()), new IsolatedServicePipeClient(),
        new SettingsStore(paths), new IsolatedSystemProxyController(), new WindowsCoreOwnershipObservationSource());
}

public static class ClashTrayRuntimeFactory
{
    // Keep SSID monitoring out of production. Only isolated tests inject a network source.
    public static ClashTrayRuntime CreateProduction(AppPaths? paths = null) => new(paths);

    public static ClashTrayRuntime CreateIsolated(AppPaths paths, HttpMessageHandler? subscriptionHttpMessageHandler = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new(RuntimeEnvironmentDependencies.Isolated(paths), subscriptionHttpMessageHandler: subscriptionHttpMessageHandler);
    }
}
