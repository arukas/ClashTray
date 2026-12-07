using ClashTray.Contracts;

namespace ClashTray.App;

internal sealed class PanelHeaderPresentation(PanelSnapshotContext snapshot, int? readyControllerPort, bool hasDashboard)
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
    public int? DashboardPort => IsLocal && IsRunning ? readyControllerPort : null;
    public string DashboardHint => !IsLocal ? "ControllerRemoteNotAvailable" : !IsRunning ? "ToolTipControllerNeedsCore"
        : hasDashboard ? "ToolTipControllerOpenDashboard" : "ToolTipControllerMissingDashboard";
    public string DashboardAccessibleName => !IsLocal ? "ControllerRemoteNotAvailable"
        : IsRunning && hasDashboard ? "AutomationOpenDashboard" : "AutomationOpenOrCopyController";
}
