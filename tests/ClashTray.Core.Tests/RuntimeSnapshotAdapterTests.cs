using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class RuntimeSnapshotAdapterTests
{
    [TestMethod]
    public void ProjectionSeparatesLocalDeviceStateFromControllerState()
    {
        ConfigurationProfile configuration = new(
            "home",
            "Home",
            "home.yaml",
            null,
            null,
            true);
        RuntimeSnapshot snapshot = CreateSnapshot(
            new CoreStatus(
                CoreState.Running,
                "v1.19.30",
                "Home",
                ProxyMode.Rule,
                12,
                34,
                100,
                200,
                3,
                4096,
                null),
            [configuration],
            new NetworkSwitchStatus(
                Available: true,
                State: NetworkSwitchState.ManualOverride,
                PermissionState: NetworkPermissionState.Allowed,
                Context: null,
                LastDecision: null,
                ErrorMessage: null));
        AppSettings settings = new(
            ActiveConfigurationId: configuration.Id,
            ControllerPort: 9191,
            SystemProxyEnabled: true,
            TunEnabled: true,
            Language: "en-US",
            Theme: "dark");

        AppSnapshot projected = RuntimeSnapshotAdapter.ToAppSnapshot(
            snapshot,
            settings,
            controllerGeneration: 17);

        Assert.AreEqual(CoreState.Running, projected.LocalDevice.CoreState);
        Assert.AreEqual(configuration.Id, projected.LocalDevice.ActiveConfigurationId);
        Assert.AreEqual("Home", projected.LocalDevice.ActiveConfigurationName);
        Assert.IsTrue(projected.LocalDevice.DesiredSystemProxyEnabled);
        Assert.IsTrue(projected.LocalDevice.DesiredTunEnabled);
        Assert.AreEqual(EndpointId.Local, projected.ActiveController.Endpoint.Id);
        Assert.AreEqual(EndpointKind.Local, projected.ActiveController.Endpoint.Kind);
        Assert.AreEqual("http://127.0.0.1:9191/", projected.ActiveController.Endpoint.BaseUri.AbsoluteUri);
        Assert.AreEqual(EndpointSessionState.Connected, projected.ActiveController.State);
        Assert.AreEqual(17, projected.ActiveController.Generation);
        Assert.AreEqual(EndpointCapabilityDefaults.Local, projected.ActiveController.Capabilities);
        Assert.AreSame(snapshot.ProxyGroups, projected.ActiveController.ProxyGroups);
        Assert.AreEqual("en-US", projected.Language);
        Assert.AreEqual("dark", projected.Theme);
        Assert.AreSame(snapshot.NetworkSwitch, projected.LocalDevice.NetworkSwitch);

        RuntimeSnapshot roundTrip = RuntimeSnapshotAdapter.ToRuntimeSnapshot(projected);
        Assert.AreSame(snapshot.NetworkSwitch, roundTrip.NetworkSwitch);
    }

    [TestMethod]
    public void NonRunningCoreProjectsAsDisconnectedWithoutInventingConfirmation()
    {
        RuntimeSnapshot snapshot = CreateSnapshot(
            new CoreStatus(
                CoreState.Failed,
                null,
                null,
                ProxyMode.Direct,
                0,
                0,
                0,
                0,
                0,
                0,
                "core failed"),
            []);
        AppSettings settings = new(
            ActiveConfigurationId: null,
            SystemProxyEnabled: true,
            TunEnabled: true);

        AppSnapshot projected = RuntimeSnapshotAdapter.ToAppSnapshot(snapshot, settings);

        Assert.AreEqual(EndpointSessionState.Disconnected, projected.ActiveController.State);
        Assert.IsNull(projected.ActiveController.LastConfirmedAt);
        Assert.IsTrue(projected.ActiveController.Capabilities.HasFlag(EndpointCapability.ControlSystemProxy));
        Assert.AreEqual(SystemProxyState.Off, projected.LocalDevice.SystemProxy);
        Assert.IsTrue(projected.LocalDevice.DesiredSystemProxyEnabled);
        Assert.AreEqual("core failed", projected.LocalDevice.ErrorMessage);
    }

    [TestMethod]
    public void ProjectionIncludesOnlyValidatedRemoteEndpointSummaries()
    {
        RuntimeSnapshot snapshot = CreateSnapshot(
            new CoreStatus(
                CoreState.Stopped,
                null,
                null,
                ProxyMode.Direct,
                0,
                0,
                0,
                0,
                0,
                0,
                null),
            []);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("HTTPS://Office.Example.Test:443"));

        AppSnapshot projected = RuntimeSnapshotAdapter.ToAppSnapshot(
            snapshot,
            new AppSettings(),
            endpoints: [
                remote,
                new EndpointDescriptor(
                    EndpointId.Local,
                    EndpointKind.Local,
                    "stale local",
                    new Uri("http://127.0.0.1:1/"),
                    EndpointTransportSecurity.Loopback)]);

        Assert.AreEqual(2, projected.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, projected.Endpoints[0].Id);
        Assert.AreEqual("http://127.0.0.1:9090/", projected.Endpoints[0].BaseUri.AbsoluteUri);
        Assert.AreEqual(new EndpointId("office"), projected.Endpoints[1].Id);
        Assert.AreEqual("https://office.example.test/", projected.Endpoints[1].BaseUri.AbsoluteUri);
    }

    [TestMethod]
    public void ProjectionRejectsDuplicateOrNonRemoteEndpointSummaries()
    {
        RuntimeSnapshot snapshot = CreateSnapshot(
            new CoreStatus(
                CoreState.Stopped,
                null,
                null,
                ProxyMode.Direct,
                0,
                0,
                0,
                0,
                0,
                0,
                null),
            []);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        Assert.ThrowsExactly<ArgumentException>(() => RuntimeSnapshotAdapter.ToAppSnapshot(
            snapshot,
            new AppSettings(),
            endpoints: [remote, remote]));
        Assert.ThrowsExactly<ArgumentException>(() => RuntimeSnapshotAdapter.ToAppSnapshot(
            snapshot,
            new AppSettings(),
            endpoints: [new EndpointDescriptor(
                new EndpointId("invalid"),
                EndpointKind.Local,
                "invalid",
                new Uri("http://127.0.0.1:9090/"),
                EndpointTransportSecurity.Loopback)]));
    }

    [TestMethod]
    public void CatalogRejectsInvalidPortsAndRemoteSummaries()
    {
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"), "Office", new Uri("https://office.example.test"));

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SnapshotEndpointCatalog.Create(0, []));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SnapshotEndpointCatalog.Create(65536, []));
        Assert.ThrowsExactly<ArgumentNullException>(() => SnapshotEndpointCatalog.Create(9090, [null!]));
        Assert.ThrowsExactly<ArgumentException>(() => SnapshotEndpointCatalog.Create(9090,
            [remote with { Security = EndpointTransportSecurity.HttpExplicitlyConfirmed }]));
        Assert.ThrowsExactly<InvalidOperationException>(() => SnapshotEndpointCatalog.Create(9090,
            [remote with { BaseUri = new Uri("http://office.example.test/") }]));
        Assert.ThrowsExactly<UriFormatException>(() => SnapshotEndpointCatalog.Create(9090,
            [remote with { BaseUri = new Uri("https://office.example.test/path") }]));
    }

    [TestMethod]
    public void ProjectionReusesReadOnlyCatalogIsolatedFromInputChanges()
    {
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"), "Office", new Uri("https://office.example.test")) with
        {
            Security = EndpointTransportSecurity.HttpsCustomCertificate,
            IsEnabled = false
        };
        EndpointDescriptor[] input = [remote];
        SnapshotEndpointCatalog catalog = SnapshotEndpointCatalog.Create(9191, input);
        input[0] = catalog.Local;

        RuntimeSnapshot snapshot = CreateSnapshot(MihomoControllerSnapshotData.InitialStatus(CoreState.Stopped), []);
        AppSnapshot projected = RuntimeSnapshotAdapter.ProjectCatalog(snapshot, new AppSettings(), catalog, 1);

        Assert.AreSame(catalog.Local, projected.ActiveController.Endpoint);
        Assert.AreEqual(9191, catalog.Local.BaseUri.Port);
        Assert.AreSame(catalog, projected.Endpoints);
        Assert.AreSame(remote, projected.Endpoints[1]);
        IList<EndpointDescriptor> alias = (IList<EndpointDescriptor>)projected.Endpoints;
        Assert.ThrowsExactly<NotSupportedException>(() => alias[0] = remote);
    }

    private static RuntimeSnapshot CreateSnapshot(
        CoreStatus core,
        IReadOnlyList<ConfigurationProfile> configurations,
        NetworkSwitchStatus? networkSwitch = null) =>
        new(
            core,
            SystemProxyState.Off,
            TunState.Off,
            SubscriptionState.Idle,
            configurations,
            [],
            [],
            [],
            [],
            [],
            [],
            [],
            null,
            networkSwitch);
}
