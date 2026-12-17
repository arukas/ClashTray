using ClashTray.Contracts;

namespace ClashTray.Core;

// Scoped to one admitted start. Every attempt uses the same settings snapshot
// and consumes the same port search budget, including local fallback after IPC.
internal sealed class CoreStartupPlan
{
    private readonly string _sourcePath;
    private readonly HashSet<int> _attemptedPorts = [];
    private int _remainingCandidates = ControllerPortAllocator.MaximumFallbackCandidates;

    private CoreStartupPlan(AppSettings settings, string sourcePath, ServiceCorePayload payload,
        MihomoProcessOptions processOptions, MihomoEffectiveListenerPlan listeners)
    {
        Settings = settings;
        _sourcePath = sourcePath;
        ServicePayload = payload;
        LocalProcess = processOptions;
        LocalControllerPort = settings.ControllerPort;
        Listeners = listeners;
    }

    public AppSettings Settings { get; }
    public ServiceCorePayload ServicePayload { get; }
    public MihomoProcessOptions LocalProcess { get; }
    public int LocalControllerPort { get; private set; }
    public MihomoEffectiveListenerPlan Listeners { get; private set; }

    public static async Task<CoreStartupPlan> PrepareAsync(
        AppPaths paths, AppSettings settings, string executable, string sourcePath,
        bool useAvailableControllerPortOnce, CancellationToken cancellationToken)
    {
        BundledGeoData.EnsureProvisioned(paths, cancellationToken);
        ServiceCorePayload payload = new(
            ConfigurationPath: Path.Combine(paths.MihomoWorkingDirectory, "active-config.yaml"),
            WorkingDirectory: paths.MihomoWorkingDirectory,
            ControllerPort: settings.ControllerPort,
            ControllerSecret: string.Empty,
            ControllerPortConflictPolicy: settings.ControllerPortConflictPolicy,
            UseAvailableControllerPortOnce: useAvailableControllerPortOnce,
            HttpPort: settings.HttpPort,
            SocksPort: settings.SocksPort,
            MixedPort: settings.MixedPort,
            AllowLan: settings.AllowLan,
            Ipv6: settings.Ipv6);
        MihomoProcessOptions processOptions = new(executable, payload.ConfigurationPath, payload.WorkingDirectory, paths.ExternalUiRoot);
        MihomoEffectiveListenerPlan listeners = await BuildListenersAsync(processOptions, sourcePath, settings, cancellationToken)
            .ConfigureAwait(false);
        CoreStartupPlan plan = new(settings, sourcePath, payload, processOptions, listeners);
        await plan.SelectLocalPortAsync(cancellationToken).ConfigureAwait(false);
        return plan;
    }

    public async Task SelectLocalPortAsync(CancellationToken cancellationToken)
    {
        ControllerPortAllocationResult allocation = CoreControllerPortPlanning.Allocate(
            Settings, ServicePayload.UseAvailableControllerPortOnce, Listeners.AllBindings,
            _attemptedPorts, _remainingCandidates, cancellationToken);
        _remainingCandidates -= allocation.FallbackCandidatesExamined;
        int port = CoreControllerPortPlanning.Require(allocation);
        if (LocalControllerPort != port)
        {
            Listeners = await BuildListenersAsync(LocalProcess, _sourcePath, Settings with { ControllerPort = port }, cancellationToken)
                .ConfigureAwait(false);
            LocalControllerPort = port;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<MihomoEffectiveListenerPlan> BuildListenersAsync(
        MihomoProcessOptions options, string sourcePath, AppSettings settings, CancellationToken cancellationToken)
    {
        await RuntimeConfigBuilder.BuildForCoreStartAsync(
            sourcePath, options.ConfigurationPath, settings with { TunEnabled = false },
            externalUiPath: options.ExternalUiDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        options.AddSafePaths(MihomoSafePaths.Collect(
            await BoundedYamlReader.ReadFileAsync(options.ConfigurationPath, cancellationToken),
            cancellationToken));
        MihomoEffectiveListenerPlan listeners = await MihomoListenerPlanAnalyzer.AnalyzeEffectiveFileAsync(
            options.ConfigurationPath, cancellationToken).ConfigureAwait(false);
        if (!listeners.ProxyPlanComplete)
        {
            throw new ServiceCommandException(ServiceErrorCode.InvalidConfiguration,
                listeners.ProxyPlanWarning ?? "无法确认有效 Mihomo 代理监听计划。");
        }
        return listeners;
    }
}
