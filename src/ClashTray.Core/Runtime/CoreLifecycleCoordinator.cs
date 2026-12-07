using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal interface ICoreOwnershipObservationSource
{
    public MihomoListenerPorts ReadControllerPorts(JsonDocument configuration, CoreRuntimeBinding binding);
    public bool IsProcessCurrent(LocalCoreProcessIdentity identity);
    public Func<LocalPortBinding, ListenerOwnerObservation> CreateListenerSnapshot(LocalCoreProcessIdentity identity, IReadOnlyList<LocalPortBinding> listeners);
}

internal sealed class WindowsCoreOwnershipObservationSource : ICoreOwnershipObservationSource
{
    public MihomoListenerPorts ReadControllerPorts(JsonDocument configuration, CoreRuntimeBinding binding) => MihomoDataParser.ParseListenerPorts(configuration);
    public bool IsProcessCurrent(LocalCoreProcessIdentity identity) => WindowsListenerOwnerTable.IsCurrentProcessIdentity(identity);
    public Func<LocalPortBinding, ListenerOwnerObservation> CreateListenerSnapshot(LocalCoreProcessIdentity identity, IReadOnlyList<LocalPortBinding> listeners) =>
        WindowsListenerOwnerTable.CreateObservation(identity, listeners).Inspect;
}

internal sealed record CoreHealthObservation(string? Version, ProxyMode? Mode, bool? TunEnabled);
internal abstract record ServiceStartDecision
{
    private ServiceStartDecision() { }
    internal sealed record UseLocal : ServiceStartDecision;
    internal sealed record AwaitConfirmation(string Message) : ServiceStartDecision;
    internal sealed record Reply(ServiceResponse Response) : ServiceStartDecision;
}

// Owns local process resources, hosting identity, binding and health evidence.
// Runtime retains operation admission, preferences, recovery and UI projection.
// No reference or callbacks to ClashTrayRuntime are held by this module.
internal sealed class CoreLifecycleCoordinator : IAsyncDisposable
{
    private ICoreOwnershipObservationSource _observations;
    private CoreRuntimeBinding? _binding;
    private HealthStamp? _health;
    private long _epoch;
    private sealed record HealthStamp(long Epoch, long ProcessGeneration, long ControllerGeneration, CoreRuntimeBinding? Binding);

    private abstract record ServiceOwnership
    {
        public sealed record AwaitingBinding(int PreferredPort) : ServiceOwnership;
        public sealed record Attached : ServiceOwnership;
    }
    private static readonly ServiceOwnership AttachedService = new ServiceOwnership.Attached();
    private volatile ServiceOwnership? _serviceOwnership;
    private readonly LocalDeviceCoordinator _device;
    private readonly ServiceCoreReconciler _serviceReconciler;

    public CoreLifecycleCoordinator(LocalDeviceCoordinator device, ICoreOwnershipObservationSource observations)
    {
        _device = device;
        _observations = observations;
        _serviceReconciler = new ServiceCoreReconciler(device);
        LocalStartup = new LocalCoreStartupTransaction(Process, () => _observations);
    }

    public MihomoProcessManager Process { get; } = new();
    public LocalCoreStartupTransaction LocalStartup { get; }
    public bool UsingServiceCore => _serviceOwnership is not null;
    public bool AwaitingServiceStart => _serviceOwnership is ServiceOwnership.AwaitingBinding;
    public void AttachService() => _serviceOwnership = AttachedService;
    public void DetachService() => _serviceOwnership = null;

    public Task<ServiceCoreReconciliation> ObserveServiceAsync(bool hasController, CoreRuntimeBinding? binding, CancellationToken lifetime) =>
        _serviceReconciler.ObserveAsync(hasController, binding, lifetime,
            (_serviceOwnership as ServiceOwnership.AwaitingBinding)?.PreferredPort);

    public async Task<ServiceStartDecision> TryStartServiceAsync(
        ServiceCorePayload payload, CancellationToken startup, CancellationToken lifetime)
    {
        try
        {
            ServiceResponse response = await _device.StartCoreAsync(payload, startup).ConfigureAwait(false);
            if (response.Succeeded)
            {
                _serviceOwnership = new ServiceOwnership.AwaitingBinding(payload.ControllerPort);
            }
            return new ServiceStartDecision.Reply(response);
        }
        catch (ServiceUnavailableException exception) when (exception.DispatchState == ServiceDispatchState.NotDispatched)
        {
            DetachService();
            return new ServiceStartDecision.UseLocal();
        }
        catch (IOException exception) when (exception is not ServiceProtocolVersionMismatchException)
        {
            // Once dispatched, retain stop ownership even if the status query is cancelled.
            _serviceOwnership = new ServiceOwnership.AwaitingBinding(payload.ControllerPort);
            return await _serviceReconciler.ObserveDispatchedStartAsync(exception, payload.ControllerPort, lifetime)
                .ConfigureAwait(false);
        }
    }

    public long Epoch => Volatile.Read(ref _epoch);
    public CoreRuntimeBinding? Binding => Volatile.Read(ref _binding);
    public long BeginTransition() => Interlocked.Increment(ref _epoch);
    public void StoreBinding(CoreRuntimeBinding? binding) => Interlocked.Exchange(ref _binding, binding);
    public void SetObservationSource(ICoreOwnershipObservationSource observations) => Volatile.Write(ref _observations, observations);
    public bool IsProcessCurrent(LocalCoreProcessIdentity identity) => _observations.IsProcessCurrent(identity);
    public Func<LocalPortBinding, ListenerOwnerObservation> CreateListenerSnapshot(LocalCoreProcessIdentity identity, IReadOnlyList<LocalPortBinding> listeners) =>
        _observations.CreateListenerSnapshot(identity, listeners);

    public async Task<CoreHealthObservation> ObserveHealthAsync(MihomoApiClient api, CoreRuntimeBinding binding, CancellationToken cancellationToken)
    {
        using JsonDocument version = await api.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        using JsonDocument configuration = await api.GetConfigurationAsync(false, cancellationToken).ConfigureAwait(false);
        RuntimeBindingValidationResult validation = RuntimeBindingValidator.Validate(binding);
        if (!validation.IsValid) { throw RuntimeBindingValidator.CreateAdmissionException(validation); }
        MihomoListenerPorts ports = _observations.ReadControllerPorts(configuration, binding);
        LocalCoreProcessIdentity identity = new(binding.ProcessId, binding.ProcessStartedUtcTicks, binding.ExecutablePath);
        Func<LocalPortBinding, ListenerOwnerObservation> inspect = CreateListenerSnapshot(identity, validation.Listeners);
        if (!binding.ControllerReady || ports.Http != binding.HttpPort || ports.Socks != binding.SocksPort || ports.Mixed != binding.MixedPort
            || !binding.HttpReady || !binding.SocksReady || binding.MixedReady && binding.MixedPort <= 0
            || !RuntimeBindingValidator.AreListenersOwned(binding, inspect) || !IsProcessCurrent(identity))
        { throw new ManagedCoreOwnershipException("当前 Mihomo 有效监听或进程所有权与运行绑定不一致。"); }
        return new CoreHealthObservation(MihomoDataParser.ParseVersion(version), MihomoDataParser.ParseMode(configuration), MihomoDataParser.ParseTunEnabled(configuration));
    }

    public bool IsHealthConfirmed(long controllerGeneration, bool hasController)
    {
        HealthStamp? stamp = Volatile.Read(ref _health);
        return hasController && stamp is not null && stamp.Epoch == Epoch && stamp.ProcessGeneration == Process.Generation
            && stamp.ControllerGeneration == controllerGeneration && ReferenceEquals(stamp.Binding, Binding);
    }
    public void ConfirmHealth(long epoch, long processGeneration, long controllerGeneration, CoreRuntimeBinding? observedBinding) =>
        Volatile.Write(ref _health, new HealthStamp(epoch, processGeneration, controllerGeneration, observedBinding));
    public void InvalidateHealth() => Volatile.Write(ref _health, null);
    public ValueTask DisposeAsync() => Process.DisposeAsync();
}
