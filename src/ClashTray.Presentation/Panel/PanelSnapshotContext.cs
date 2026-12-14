using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.App;

// Created from one application observation. Pages cannot pair data from one
// controller with a writable flag, identity or target captured from another.
internal sealed record PanelSnapshotContext
{
    private PanelSnapshotContext(AppSnapshot snapshot)
    {
        Device = snapshot.LocalDevice;
        Endpoints = snapshot.Endpoints;
        ControllerSessionSnapshot controller = snapshot.ActiveController;
        EndpointCapability supported = controller.Endpoint.Kind switch
        {
            EndpointKind.Local => EndpointCapabilityDefaults.Local,
            EndpointKind.Remote => EndpointCapabilityDefaults.Remote,
            _ => EndpointCapability.None
        };
        EndpointCapability capabilities = controller.Capabilities & supported;
        Controller = capabilities == controller.Capabilities ? controller : controller with { Capabilities = capabilities };
        Pages = RuntimeSnapshotAdapter.ToRuntimeSnapshot(snapshot with { ActiveController = Controller });
    }

    public LocalDeviceSnapshot Device { get; }
    public IReadOnlyList<EndpointDescriptor> Endpoints { get; }
    public ControllerSessionSnapshot Controller { get; }
    public RuntimeSnapshot Pages { get; }
    public ReadyControllerSnapshot? ReadyController => Controller.Endpoint.Kind == EndpointKind.Local
        && Device.CoreState == CoreState.Running && Pages.Core.State == CoreState.Running
        && Controller.State == EndpointSessionState.Connected
        && Device.ReadyController is { Port: >= 1 and <= 65535 } ready
        && Controller.Endpoint.BaseUri.Port == ready.Port ? ready : null;
    public bool ControllerWritable => Controller.Endpoint.Kind == EndpointKind.Local
        || (Controller.Endpoint.Kind == EndpointKind.Remote && Controller.State == EndpointSessionState.Connected);
    public EndpointCapability ControllerCapabilities => Controller.Capabilities;
    public string ControllerIdentity => $"{Controller.Endpoint.Id.Value}:{Controller.Generation}";
    public EndpointCommandTarget CommandTarget => new(Controller.Endpoint.Id, Controller.Generation);
    public bool AllowsModeSwitch => EndpointCapabilityPolicy.Allows(ControllerWritable, ControllerCapabilities, EndpointCapability.SwitchMode);
    public EndpointCommandTarget? ModeSwitchTarget => Pages.Core.State == CoreState.Running && AllowsModeSwitch ? CommandTarget : null;

    internal static bool CanRefreshPage(AppSnapshot snapshot) => snapshot.ActiveController.Endpoint.Kind switch
    {
        EndpointKind.Local => snapshot.LocalDevice.CoreState == CoreState.Running,
        EndpointKind.Remote => snapshot.ActiveController.State == EndpointSessionState.Connected,
        _ => false
    };

    public static PanelSnapshotContext Create(AppSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new(snapshot);
    }
}

internal static class TrayStateProjection
{
    public static TrayState FromDevice(LocalDeviceSnapshot device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.CoreState is CoreState.Failed
            ? TrayState.Error
            : device.CoreState is CoreState.Validating or CoreState.Starting or CoreState.Stopping or CoreState.Restarting
                ? TrayState.Connecting
                : device.Tun is TunState.On
                    ? TrayState.Tun
                    : device.SystemProxy is SystemProxyState.On
                        ? TrayState.SystemProxy
                        : device.CoreState is CoreState.Running
                            ? TrayState.Running
                            : device.CoreState is CoreState.Stopped
                                ? TrayState.Paused
                                : TrayState.Stopped;
    }
}
