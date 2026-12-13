using ClashTray.Contracts;

namespace ClashTray.Core;

internal sealed record MihomoListenerPlan(
    IReadOnlyList<LocalPortBinding> Bindings,
    bool IsComplete,
    string? Warning)
{
    public IReadOnlyList<RuntimeListenerBinding> ToContractBindings() =>
        ToContractBindings(Bindings, preserveDualMode: false);

    internal static IReadOnlyList<RuntimeListenerBinding> ToContractBindings(
        IEnumerable<LocalPortBinding> bindings,
        bool preserveDualMode) => bindings
        .Select(binding => new RuntimeListenerBinding(
            binding.Name,
            binding.Address.ToString(),
            binding.Port,
            binding.Transport == PortTransport.Tcp
                ? RuntimeListenerTransport.Tcp
                : RuntimeListenerTransport.Udp,
            preserveDualMode && binding.DualMode))
        .ToArray();
}

internal sealed record MihomoEffectiveListenerPlan(
    IReadOnlyList<LocalPortBinding> ProxyBindings,
    MihomoListenerPlan AdditionalListenerPlan,
    bool ProxyPlanComplete,
    string? ProxyPlanWarning)
{
    public bool IsComplete => ProxyPlanComplete && AdditionalListenerPlan.IsComplete;

    public string? Warning
    {
        get
        {
            string[] warnings = new[] { ProxyPlanWarning, AdditionalListenerPlan.Warning }
                .Where(warning => !string.IsNullOrWhiteSpace(warning))
                .Cast<string>()
                .ToArray();
            return warnings.Length == 0 ? null : string.Join("；", warnings);
        }
    }

    public IReadOnlyList<LocalPortBinding> AllBindings => ProxyBindings
        .Concat(AdditionalListenerPlan.Bindings)
        .ToArray();

    public IReadOnlyList<RuntimeListenerBinding> ToContractBindings() =>
        MihomoListenerPlan.ToContractBindings(AllBindings, preserveDualMode: true);
}
