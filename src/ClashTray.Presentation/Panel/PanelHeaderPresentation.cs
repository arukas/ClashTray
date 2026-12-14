using ClashTray.Contracts;

namespace ClashTray.App;

internal sealed class PanelHeaderPresentation(PanelSnapshotContext snapshot)
{
    private CoreState State => snapshot.Pages.Core.State;
    public bool IsLocal => snapshot.Controller.Endpoint.Kind == EndpointKind.Local;
    public bool IsRunning => State == CoreState.Running;
    public bool CanManageCore => IsLocal && State is not (CoreState.Validating or CoreState.Starting or CoreState.Stopping or CoreState.Restarting);
    public ProxyMode? SelectedMode => IsRunning ? snapshot.Pages.Core.Mode : null;
    public bool CanSwitchMode => snapshot.ModeSwitchTarget.HasValue;
    public string? ModeHint => !snapshot.ControllerWritable ? "RemoteControllerReadOnly"
        : !snapshot.AllowsModeSwitch ? "RemoteControllerCapabilityUnavailable" : null;
    public string StateKey => IsLocal ? PanelDisplayFormatting.CoreStateKey(State) : PanelDisplayFormatting.EndpointStateKey(snapshot.Controller.State);
    public PanelStatusTone Tone => IsLocal ? PanelStatusPresentation.CoreTone(State) : PanelStatusPresentation.EndpointTone(snapshot.Controller.State);
    public string CoreActionHint => !IsLocal ? "RemoteCoreActionUnavailable" : IsRunning ? "ToolTipRestartCore" : "ToolTipStartCore";
    public int? DashboardPort => snapshot.ReadyController?.Port;
    public string? DashboardAddress => snapshot.ReadyController is { } ready
        ? $"127.0.0.1:{ready.Port}/" + (ready.HasDashboard ? "ui/" : string.Empty) : null;
    public string UnavailableKey => IsRunning ? "ControllerPending" : "ControllerCoreNotRunning";
    public string DashboardHint => !IsLocal ? "ControllerRemoteNotAvailable" : !IsRunning ? "ToolTipControllerNeedsCore"
        : snapshot.ReadyController is not { } ready ? "ControllerActualAddressNotConfirmed"
        : ready.HasDashboard ? "ToolTipControllerOpenDashboard" : "ToolTipControllerMissingDashboard";
    public string DashboardAccessibleName => snapshot.ReadyController is not { } ready ? DashboardHint
        : ready.HasDashboard ? "AutomationOpenDashboard" : "AutomationCopyController";
}
