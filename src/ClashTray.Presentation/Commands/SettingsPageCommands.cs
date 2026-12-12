using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.App;

internal sealed record PageCommandResult(bool Admitted, bool Succeeded, string? Error, PageCommandRunner? PresentationOwner = null, long PageGeneration = 0)
{
    // The UI continuation may be queued behind navigation after the operation
    // completes. Validate when presentation occurs, not just at completion.
    internal Func<bool>? IsCurrent { get; init; }
    public bool CanPresent => PresentationOwner?.CanPresent(PageGeneration) == true && (IsCurrent?.Invoke() ?? true);
}

internal sealed class PageCommandRunner(Action<Exception>? reportError = null)
{
    private int _busy;
    private long _pageGeneration;
    private bool _active = true;
    public bool IsBusy => Volatile.Read(ref _busy) != 0;
    public bool CanPresent(long generation) => Volatile.Read(ref _active) && generation == Volatile.Read(ref _pageGeneration);
    public void Activate() { Interlocked.Increment(ref _pageGeneration); Volatile.Write(ref _active, true); }
    public void Deactivate() { Volatile.Write(ref _active, false); Interlocked.Increment(ref _pageGeneration); }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The awaitable page boundary returns sanitized failures; leaving a page only suppresses presentation, not already admitted side effects.")]
    public async Task<PageCommandResult> RunAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) { return new(false, false, null); }
        long generation = Volatile.Read(ref _pageGeneration);
        try
        {
            await operation().ConfigureAwait(false);
            return new(true, true, null, this, generation);
        }
        catch (Exception exception)
        {
            reportError?.Invoke(exception);
            return new(true, false, ErrorSanitizer.Sanitize(exception), this, generation);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by SettingsPage in the App assembly; tests reference this production assembly without WinUI.")]
internal sealed class SettingsPageCommands(ClashTrayRuntime runtime, Action<Exception>? reportError = null)
{
    public PageCommandRunner Settings { get; } = new(reportError);
    public PageCommandRunner Network { get; } = new(reportError);
    public PageCommandRunner Maintenance { get; } = new(reportError);
    public PageCommandRunner Endpoints { get; } = new(reportError);
    public PageCommandRunner NetworkRules { get; } = new(reportError);
    public void Activate() { Settings.Activate(); Network.Activate(); Maintenance.Activate(); Endpoints.Activate(); NetworkRules.Activate(); }
    public void Deactivate() { Settings.Deactivate(); Network.Deactivate(); Maintenance.Deactivate(); Endpoints.Deactivate(); NetworkRules.Deactivate(); }
    public Task<PageCommandResult> SaveAsync(AppSettingsPatch patch) => Settings.RunAsync(() => runtime.UpdateSettingsAsync(patch, reconcileStartup: true));
    public Task<PageCommandResult> SetSystemProxyAsync(bool enabled) => Network.RunAsync(() => runtime.SetSystemProxyAsync(enabled));
    public Task<PageCommandResult> SetTunAsync(bool enabled) => Network.RunAsync(() => runtime.SetTunAsync(enabled));
    public Task<PageCommandResult> ClearDnsAsync(EndpointCommandTarget? target) => Maintenance.RunAsync(() => runtime.ClearDnsCacheAsync(target));
    public Task<PageCommandResult> ClearFakeIpAsync(EndpointCommandTarget? target) => Maintenance.RunAsync(() => runtime.ClearFakeIpCacheAsync(target));
    public Task<PageCommandResult> UpdateGeoAsync(EndpointCommandTarget? target) => Maintenance.RunAsync(() => runtime.UpdateGeoAsync(target));
    public Task<PageCommandResult> RefreshProviderAsync(string name, bool ruleProvider, EndpointCommandTarget? target) =>
        Maintenance.RunAsync(() => runtime.RefreshProviderAsync(name, ruleProvider, target));
    public Task<PageCommandResult> InstallCoreAsync(CoreUpdateManifest manifest) => Maintenance.RunAsync(() => runtime.InstallCoreUpdateAsync(manifest));
    public async Task<(PageCommandResult Result, CoreUpdateCheckResult? Check)> CheckCoreUpdateAsync()
    {
        CoreUpdateCheckResult? check = null;
        PageCommandResult result = await Maintenance.RunAsync(async () => check = await runtime.CheckForCoreUpdateAsync()).ConfigureAwait(false);
        return (result, check);
    }
    public Task<PageCommandResult> SaveNetworkRulesAsync(NetworkSwitchRuleSet rules) => NetworkRules.RunAsync(() => runtime.UpdateNetworkSwitchRulesAsync(rules));
    public Task<PageCommandResult> ResumeNetworkRulesAsync() => NetworkRules.RunAsync(() => runtime.ClearNetworkSwitchManualOverrideAsync());
}
