using ClashTray.App;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class PanelSnapshotContextTests
{
    [TestMethod]
    public void DashboardUsesOnlyTheConfirmedAddressFromItsOwnSnapshot()
    {
        RuntimeSnapshot local = new(new(CoreState.Running, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);
        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(local, new(), localControllerPort: 9001);
        PanelHeaderPresentation Header(ReadyControllerSnapshot? ready) => new(PanelSnapshotContext.Create(app with
        {
            LocalDevice = app.LocalDevice with { ReadyController = ready }
        }));

        PanelHeaderPresentation pending = Header(null);
        Assert.AreEqual("ControllerPending", pending.UnavailableKey);
        Assert.AreEqual("ControllerActualAddressNotConfirmed", pending.DashboardHint);
        Assert.AreEqual(pending.DashboardHint, pending.DashboardAccessibleName);
        Assert.IsNull(Header(new(9002, true)).DashboardPort);
        Assert.IsNull(Header(new(0, true)).DashboardPort);
        PanelHeaderPresentation copy = Header(new(9001, false));
        Assert.AreEqual("127.0.0.1:9001/", copy.DashboardAddress);
        Assert.AreEqual("ToolTipControllerMissingDashboard", copy.DashboardHint);
        Assert.AreEqual("AutomationCopyController", copy.DashboardAccessibleName);
        PanelHeaderPresentation open = Header(new(9001, true));
        Assert.AreEqual("127.0.0.1:9001/ui/", open.DashboardAddress);
        Assert.AreEqual("AutomationOpenDashboard", open.DashboardAccessibleName);
        Assert.IsNull(pending.DashboardAddress);
    }

    [TestMethod]
    public void PanelActionsRequireAKnownEndpointKindAndConfirmedWritableSession()
    {
        RuntimeSnapshot local = new(new(CoreState.Running, "local", null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.On, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);
        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(local, new());
        EndpointKind[] kinds = [EndpointKind.Local, EndpointKind.Remote, (EndpointKind)(-1), (EndpointKind)42];
        EndpointCapability[] grants = [EndpointCapability.None, EndpointCapability.SwitchMode, EndpointCapability.ControlTun, (EndpointCapability)int.MaxValue];
        foreach (EndpointKind kind in kinds)
        {
            foreach (EndpointSessionState state in Enum.GetValues<EndpointSessionState>())
            {
                foreach (EndpointCapability granted in grants)
                {
                    ControllerSessionSnapshot observation = app.ActiveController with
                    {
                        Endpoint = app.ActiveController.Endpoint with { Kind = kind }, State = state, Capabilities = granted
                    };
                    AppSnapshot snapshot = app with { ActiveController = observation };
                    PanelSnapshotContext panel = PanelSnapshotContext.Create(snapshot);
                    bool writable = kind == EndpointKind.Local || (kind == EndpointKind.Remote && state == EndpointSessionState.Connected);
                    Assert.AreEqual(writable, PanelSnapshotContext.CanRefreshPage(snapshot));
                    Assert.AreEqual(kind == EndpointKind.Remote && state == EndpointSessionState.Connected,
                        PanelSnapshotContext.CanRefreshPage(snapshot with { LocalDevice = app.LocalDevice with { CoreState = CoreState.Stopped } }));
                    Assert.AreEqual(writable, panel.ControllerWritable, $"{kind}, {state}");
                    foreach (EndpointCommand command in Enum.GetValues<EndpointCommand>())
                    {
                        EndpointCommandDecision policy = EndpointCommandPolicy.Evaluate(kind, granted, command);
                        bool advertised = policy.RequiredCapability != EndpointCapability.None
                            && (panel.ControllerCapabilities & policy.RequiredCapability) == policy.RequiredCapability;
                        Assert.AreEqual(policy.Allowed, advertised, $"{kind}, {command}, {granted}");
                    }
                    Assert.AreEqual(writable && EndpointCommandPolicy.Evaluate(kind, granted, EndpointCommand.SwitchMode).Allowed,
                        panel.ModeSwitchTarget.HasValue);
                    if (kind is not (EndpointKind.Local or EndpointKind.Remote)) { Assert.AreEqual(EndpointCapability.None, panel.ControllerCapabilities); }
                    Assert.AreSame(app.LocalDevice, panel.Device);
                }
            }
        }
    }

    [TestMethod]
    public void RemoteControllerStatusDoesNotReplaceLocalTrayOrNetworkFacts()
    {
        RuntimeSnapshot local = new(new(CoreState.Running, "local", null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.On, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);
        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(local, new());
        EndpointDescriptor remote = new(new("remote"), EndpointKind.Remote, "Remote", new("https://example.test/"), EndpointTransportSecurity.HttpsSystemTrust);
        ControllerSessionSnapshot controller = app.ActiveController with
        {
            Endpoint = remote, Generation = 17, State = EndpointSessionState.Failed,
            Status = local.Core with { State = CoreState.Failed, Version = "remote" },
            Capabilities = EndpointCapabilityDefaults.Remote
        };
        PanelSnapshotContext context = PanelSnapshotContext.Create(app with { ActiveController = controller });

        Assert.AreEqual(TrayState.SystemProxy, TrayStateProjection.FromDevice(context.Device));
        Assert.AreSame(controller, context.Controller);
        Assert.AreEqual(CoreState.Failed, context.Pages.Core.State);
        Assert.AreEqual(SystemProxyState.On, context.Pages.SystemProxy);
        Assert.AreEqual(TunState.Off, context.Pages.Tun);
        Assert.AreEqual(new EndpointCommandTarget(remote.Id, 17), context.CommandTarget);
        Assert.AreEqual("remote:17", context.ControllerIdentity);
    }

    [TestMethod]
    [DataRow(EndpointSessionState.Connected, true)]
    [DataRow(EndpointSessionState.Reconnecting, false)]
    [DataRow(EndpointSessionState.Failed, false)]
    public void RemoteContextUsesOneObservationForPermissionAndCommandTarget(EndpointSessionState state, bool writable)
    {
        RuntimeSnapshot local = new(new(CoreState.Stopped, null, null, ProxyMode.Rule, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);
        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(local, new());
        EndpointDescriptor remote = new(new("remote"), EndpointKind.Remote, "Remote",
            new("https://example.test/"), EndpointTransportSecurity.HttpsSystemTrust);
        PanelSnapshotContext previous = PanelSnapshotContext.Create(app);
        PanelSnapshotContext current = PanelSnapshotContext.Create(app with
        {
            ActiveController = app.ActiveController with
            {
                Endpoint = remote, Generation = 42, State = state,
                Capabilities = EndpointCapabilityDefaults.Local | EndpointCapabilityDefaults.Remote
            }
        });

        Assert.AreEqual(writable, current.ControllerWritable);
        Assert.AreEqual(EndpointCapabilityDefaults.Remote, current.ControllerCapabilities);
        Assert.AreEqual(new EndpointCommandTarget(remote.Id, 42), current.CommandTarget);
        Assert.AreEqual("remote:42", current.ControllerIdentity);
        Assert.AreEqual(EndpointId.Local, previous.CommandTarget.EndpointId);
        Assert.AreSame(app.LocalDevice, current.Device);
    }

    [TestMethod]
    [DataRow(EndpointKind.Local, CoreState.Starting, EndpointSessionState.Connecting, true, false, false)]
    [DataRow(EndpointKind.Local, CoreState.Running, EndpointSessionState.Connected, true, true, true)]
    [DataRow(EndpointKind.Remote, CoreState.Running, EndpointSessionState.Connected, true, false, true)]
    [DataRow(EndpointKind.Remote, CoreState.Running, EndpointSessionState.Connected, false, false, false)]
    [DataRow(EndpointKind.Remote, CoreState.Running, EndpointSessionState.Reconnecting, true, false, false)]
    public void HeaderActionsUseTheDisplayedControllerAndItsConfirmedCapabilities(
        EndpointKind kind, CoreState state, EndpointSessionState session, bool grantsMode, bool canManageCore, bool canSwitch)
    {
        RuntimeSnapshot local = new(new(state, null, null, ProxyMode.Global, 0, 0, 0, 0, 0, 0, null),
            SystemProxyState.Off, TunState.Off, SubscriptionState.Idle, [], [], [], [], [], [], [], [], null);
        AppSnapshot snapshot = RuntimeSnapshotAdapter.ToAppSnapshot(local, new());
        ControllerSessionSnapshot controller = snapshot.ActiveController with
        {
            Endpoint = snapshot.ActiveController.Endpoint with { Kind = kind, Id = kind == EndpointKind.Local ? EndpointId.Local : new("remote") },
            Capabilities = grantsMode ? EndpointCapability.SwitchMode : EndpointCapability.None,
            State = session,
            Generation = 17
        };
        PanelSnapshotContext context = PanelSnapshotContext.Create(snapshot with
        {
            ActiveController = controller with { Endpoint = controller.Endpoint with { BaseUri = new("http://127.0.0.1:9001/") } },
            LocalDevice = snapshot.LocalDevice with { ReadyController = new(9001, true) }
        });
        PanelHeaderPresentation header = new(context);

        Assert.AreEqual(canManageCore, header.CanManageCore);
        Assert.AreEqual(canSwitch, header.CanSwitchMode);
        Assert.AreEqual(canSwitch ? context.CommandTarget : (EndpointCommandTarget?)null, context.ModeSwitchTarget);
        Assert.AreEqual(state == CoreState.Running ? ProxyMode.Global : (ProxyMode?)null, header.SelectedMode);
        Assert.AreEqual(kind == EndpointKind.Local && state == CoreState.Running ? 9001 : (int?)null, header.DashboardPort);
    }
}
