using System.Net;
using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record ControllerPortAllocationResult(
    int? Port,
    bool UsedFallback,
    PortPlanConflict? Conflict,
    int FallbackCandidatesExamined = 0)
{
    public bool Succeeded => Port is not null;
}

/// <summary>
/// Selects an actual controller port while leaving all non-controller
/// listeners fixed. Production still probes the Windows sockets; the small
/// delegate seams make candidate budgets deterministic in tests.
/// </summary>
internal static class ControllerPortAllocator
{
    public const int MinimumFallbackPort = 49152;
    public const int MaximumFallbackPort = 65535;
    public const int MaximumFallbackCandidates = 16;
    public const int MaximumStartAttempts = 3;

    public static ControllerPortAllocationResult Allocate(
        int preferredPort,
        ControllerPortConflictPolicy policy,
        bool useAvailablePortOnce,
        IReadOnlyList<LocalPortBinding> fixedListeners,
        Func<int> nextCandidate,
        Func<IReadOnlyList<LocalPortBinding>, LocalPortPlanResult>? probePlan = null,
        HashSet<int>? attemptedPorts = null,
        int maximumFallbackCandidates = MaximumFallbackCandidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fixedListeners);
        ArgumentNullException.ThrowIfNull(nextCandidate);
        if (preferredPort is < 1 or > MaximumFallbackPort)
        {
            throw new ArgumentOutOfRangeException(nameof(preferredPort));
        }

        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maximumFallbackCandidates);

        probePlan ??= bindings => LocalPortProbe.ProbePlan(bindings, cancellationToken);
        HashSet<int> seen = attemptedPorts ?? [];
        cancellationToken.ThrowIfCancellationRequested();
        LocalPortPlanResult preferred;
        if (seen.Add(preferredPort))
        {
            preferred = Probe(preferredPort, fixedListeners, probePlan);
            if (preferred.IsAvailable)
            {
                return new ControllerPortAllocationResult(preferredPort, false, null);
            }
        }
        else
        {
            preferred = new LocalPortPlanResult(new PortPlanConflict(
                new LocalPortBinding("controller", IPAddress.Loopback, preferredPort, PortTransport.Tcp),
                new PortProbeResult(PortProbeStatus.InUse)));
        }

        bool automatic = policy == ControllerPortConflictPolicy.AutomaticFallback || useAvailablePortOnce;
        if (!automatic || IsFixedListenerConflict(preferred.Conflict!))
        {
            return new ControllerPortAllocationResult(null, false, preferred.Conflict);
        }

        PortPlanConflict? lastConflict = preferred.Conflict;
        int examined = 0;
        int draws = 0;
        int maximumDraws = checked(maximumFallbackCandidates * 4 + 4);
        while (examined < maximumFallbackCandidates && draws++ < maximumDraws)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int candidate = nextCandidate();
            if (candidate is < MinimumFallbackPort or > MaximumFallbackPort || !seen.Add(candidate))
            {
                continue;
            }

            examined++;
            LocalPortPlanResult plan = Probe(candidate, fixedListeners, probePlan);
            if (plan.IsAvailable)
            {
                return new ControllerPortAllocationResult(candidate, true, null, examined);
            }

            if (IsFixedListenerConflict(plan.Conflict!))
            {
                return new ControllerPortAllocationResult(null, true, plan.Conflict, examined);
            }

            lastConflict = plan.Conflict;
        }

        return new ControllerPortAllocationResult(null, true, lastConflict, examined);
    }

    private static LocalPortPlanResult Probe(
        int controllerPort,
        IReadOnlyList<LocalPortBinding> fixedListeners,
        Func<IReadOnlyList<LocalPortBinding>, LocalPortPlanResult> probePlan)
    {
        List<LocalPortBinding> bindings = new(fixedListeners.Count + 1)
        {
            new LocalPortBinding("controller", IPAddress.Loopback, controllerPort, PortTransport.Tcp)
        };
        bindings.AddRange(fixedListeners);
        return probePlan(bindings);
    }

    private static bool IsFixedListenerConflict(PortPlanConflict conflict) =>
        conflict.Listener.Name != "controller"
        && !(conflict.IsInternalConflict && conflict.ConflictingWith == "controller");
}
