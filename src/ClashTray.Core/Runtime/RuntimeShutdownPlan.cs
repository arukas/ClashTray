using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;

namespace ClashTray.Core;

// The executor and the recovery report must account for the same observed owners.
internal sealed class RuntimeShutdownPlan
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "An unknown process identity must be retained as a recovery failure while other shutdown work continues.")]
    public RuntimeShutdownPlan(RuntimeSnapshot snapshot, CoreLifecycleCoordinator lifecycle, bool hasController,
        Func<LocalCoreProcessIdentity?>? identityProvider)
    {
        ServiceOwnsCore = lifecycle.UsingServiceCore;
        CoreState processState = lifecycle.Process.State;
        try
        {
            LocalIdentity = identityProvider?.Invoke() ?? lifecycle.Process.CaptureRunningProcessIdentity();
        }
        catch (Exception exception)
        {
            IdentityFailure = exception;
        }
        NeedsLocalRecovery = !ServiceOwnsCore && (MayHaveProcess(processState) || LocalIdentity is not null || IdentityFailure is not null);
        NeedsTunCleanup = ServiceOwnsCore && snapshot.Tun is not (TunState.Off or TunState.Unavailable);
        NeedsProxyRestore = snapshot.SystemProxy is SystemProxyState.On or SystemProxyState.RestoreRequired;
        NeedsCoreStop = ServiceOwnsCore || NeedsLocalRecovery || MayHaveProcess(snapshot.Core.State) || hasController;
    }

    public bool ServiceOwnsCore { get; }
    public bool NeedsLocalRecovery { get; }
    public bool NeedsTunCleanup { get; }
    public bool NeedsProxyRestore { get; }
    public bool NeedsCoreStop { get; }
    public LocalCoreProcessIdentity? LocalIdentity { get; }
    public Exception? IdentityFailure { get; }

    public bool MustKeepCoreRunning(TunState currentTun) => NeedsTunCleanup && currentTun != TunState.Off;

    private static bool MayHaveProcess(CoreState state) =>
        state is CoreState.Starting or CoreState.Running or CoreState.Stopping or CoreState.Restarting;
}
