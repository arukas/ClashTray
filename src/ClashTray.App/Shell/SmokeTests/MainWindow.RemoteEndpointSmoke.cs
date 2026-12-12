using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ClashTray.Core;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task VerifyRemoteFreshnessPresentationAsync(string directory, RuntimeSnapshot sample)
    {
        AppSnapshot local = _runtime!.AppSnapshot;
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("smoke-remote"),
            "示例远程端点",
            new Uri("https://remote.example.test"));
        DateTimeOffset lastConfirmedAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        RuntimeSnapshot remoteData = sample with
        {
            Connections = [new ConnectionInfo(
                "smoke-connection",
                "tcp",
                "127.0.0.1:1234",
                "example.test:443",
                "MATCH",
                "代理",
                128,
                256,
                DateTimeOffset.UtcNow.AddMinutes(-1))],
            Rules = [new RuleInfo("MATCH", "example.test", "代理", 1)],
            Logs = [new LogEntry(DateTimeOffset.UtcNow.AddMinutes(-1), "mihomo", "info", "remote data")]
        };
        ControllerSessionSnapshot remoteController = new(
            remote,
            EndpointSessionState.Reconnecting,
            1,
            lastConfirmedAt,
            remoteData.Core,
            remoteData.ProxyGroups,
            remoteData.ProxyNodes,
            remoteData.Connections,
            remoteData.Rules,
            remoteData.Providers,
            remoteData.RuleProviders,
            remoteData.Logs,
            EndpointCapabilityDefaults.Remote,
            "smoke stale controller",
            ErrorCode.EndpointStaleResult);
        AppSnapshot remoteSnapshot = local with
        {
            ActiveController = remoteController,
            Endpoints = local.Endpoints.Append(remote).ToArray()
        };

        UpdateAppSnapshot(remoteSnapshot);
        RootGrid.UpdateLayout();
        string expectedFreshness = LocalizationService.Format(
            "ControllerLastConfirmedFormat",
            lastConfirmedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        if (CoreStateText.Text != LocalizationService.Get("ControllerStateReconnecting")
            || ControllerFreshnessText.Visibility != Visibility.Visible
            || ControllerFreshnessText.Text != expectedFreshness
            || !string.Equals(
                ControllerEndpointButton.Content as string,
                LocalizationService.Format("ControllerRemoteFormat", remote.DisplayName),
                StringComparison.Ordinal)
            || CoreActionButton.IsEnabled
            || RuleModeButton.IsEnabled
            || GlobalModeButton.IsEnabled
            || DirectModeButton.IsEnabled
            || !ErrorBanner.IsOpen
            || !ErrorBanner.Message.Contains(
                LocalizationService.Get("ControllerErrorStale"),
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Remote stale state was not visible or local controls were enabled.");
        }

        StackPanel remoteGroups = (StackPanel)_proxyPage!.FindName("GroupsPanel");
        if (remoteGroups.Children.Count == 0
            || ((Grid)((StackPanel)((Border)remoteGroups.Children[0]).Child).Children[0]).Children[2] is not Button remoteTestButton
            || remoteTestButton.IsEnabled)
        {
            throw new InvalidOperationException("Remote stale proxy actions were not disabled.");
        }

        await SaveDiagnosticFrameAsync(directory, "remote-stale-controller");

        NavigateTo(ControllerPanelPage.Rules);
        await Task.Delay(50);
        if (((Button)_rulesPage!.FindName("RefreshRulesButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote stale rule refresh was not disabled.");
        }

        NavigateTo(ControllerPanelPage.Connections);
        await Task.Delay(50);
        ListView remoteConnections = (ListView)_connectionsPage!.FindName("ConnectionsListView");
        remoteConnections.SelectedIndex = 0;
        await Task.Delay(20);
        if (((Button)_connectionsPage!.FindName("CloseAllButton")).IsEnabled
            || ((Button)_connectionsPage.FindName("CloseSelectedButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote stale connection actions were not disabled.");
        }

        NavigateTo(ControllerPanelPage.Logs);
        await Task.Delay(50);
        if (((Button)_logsPage!.FindName("ClearLogsButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote stale log clearing was not disabled.");
        }

        NavigateTo(ControllerPanelPage.Settings);
        await Task.Delay(50);
        ListView remoteProviders = (ListView)FindSettingsControl(_settingsPage!, "ProvidersListView");
        remoteProviders.SelectedIndex = 0;
        await Task.Delay(20);
        if (((Button)FindSettingsControl(_settingsPage!, "ClearDnsButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "ClearFakeIpButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "UpdateGeoButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "RefreshProviderButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote stale maintenance actions were not disabled.");
        }

        NavigateTo(ControllerPanelPage.Proxy);
        ControllerSessionSnapshot connectedController = remoteController with
        {
            State = EndpointSessionState.Connected,
            ErrorMessage = null,
            ErrorCode = ErrorCode.None
        };
        UpdateAppSnapshot(remoteSnapshot with { ActiveController = connectedController });
        RootGrid.UpdateLayout();
        StackPanel connectedGroups = (StackPanel)_proxyPage!.FindName("GroupsPanel");
        if (!RuleModeButton.IsEnabled
            || !GlobalModeButton.IsEnabled
            || !DirectModeButton.IsEnabled
            || connectedGroups.Children.Count == 0
            || ((Grid)((StackPanel)((Border)connectedGroups.Children[0]).Child).Children[0]).Children[2] is not Button connectedTestButton
            || !connectedTestButton.IsEnabled)
        {
            throw new InvalidOperationException("Connected remote controller actions did not recover.");
        }

        string group = connectedController.ProxyGroups[0].Name;
        TextBlock delay = (TextBlock)_proxyPage.FindName("DelayText");
        TaskCompletionSource<IReadOnlyDictionary<string, int?>> old = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IReadOnlyDictionary<string, int?>> current = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previousTest = _proxyPage.TestGroupAsync(group, connectedTestButton, target =>
            target == new EndpointCommandTarget(remote.Id, 1) ? old.Task : throw new InvalidOperationException("Wrong target."));
        connectedController = connectedController with { Generation = 2 };
        UpdateAppSnapshot(remoteSnapshot with { ActiveController = connectedController });
        Button CurrentTestButton() => (Button)((Grid)((StackPanel)((Border)connectedGroups.Children[0]).Child).Children[0]).Children[2];
        if (!CurrentTestButton().IsEnabled || delay.Text.Length != 0)
        {
            throw new InvalidOperationException("New generation inherited a busy delay test.");
        }
        Task currentTest = _proxyPage.TestGroupAsync(group, CurrentTestButton(), target =>
            target == new EndpointCommandTarget(remote.Id, 2) ? current.Task : throw new InvalidOperationException("Wrong target."));
        old.SetException(new InvalidOperationException("Expired delay response"));
        await previousTest;
        if (CurrentTestButton().IsEnabled || delay.Text != LocalizationService.Format("TestingGroupFormat", group))
        {
            throw new InvalidOperationException("An expired test overwrote the current test.");
        }
        current.SetResult(new Dictionary<string, int?> { ["node"] = 20 });
        await currentTest;
        if (!CurrentTestButton().IsEnabled || delay.Text != LocalizationService.Format("TestCompleteFormat", group, 1, 0))
        {
            throw new InvalidOperationException("The current delay test did not complete.");
        }

        EndpointCapability restrictedCapabilities = EndpointCapabilityDefaults.Remote
            & ~EndpointCapability.ObserveRules
            & ~EndpointCapability.ObserveProviders
            & ~EndpointCapability.SwitchMode
            & ~EndpointCapability.SwitchProxy
            & ~EndpointCapability.TestDelay
            & ~EndpointCapability.RefreshProvider
            & ~EndpointCapability.CloseConnection
            & ~EndpointCapability.ClearCache
            & ~EndpointCapability.UpdateGeo;
        UpdateAppSnapshot(remoteSnapshot with
        {
            ActiveController = connectedController with { Capabilities = restrictedCapabilities }
        });
        RootGrid.UpdateLayout();
        StackPanel restrictedGroups = (StackPanel)_proxyPage!.FindName("GroupsPanel");
        if (RuleModeButton.IsEnabled
            || GlobalModeButton.IsEnabled
            || DirectModeButton.IsEnabled
            || restrictedGroups.Children.Count == 0
            || ((Grid)((StackPanel)((Border)restrictedGroups.Children[0]).Child).Children[0]).Children[2] is not Button restrictedTestButton
            || restrictedTestButton.IsEnabled)
        {
            throw new InvalidOperationException("Remote capability restrictions were not reflected in the proxy controls.");
        }

        NavigateTo(ControllerPanelPage.Rules);
        await Task.Delay(50);
        if (((Button)_rulesPage!.FindName("RefreshRulesButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote capability restrictions were not reflected in rule refresh.");
        }

        NavigateTo(ControllerPanelPage.Connections);
        await Task.Delay(50);
        if (((Button)_connectionsPage!.FindName("CloseAllButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote capability restrictions were not reflected in connection actions.");
        }

        NavigateTo(ControllerPanelPage.Settings);
        await Task.Delay(50);
        if (((Button)FindSettingsControl(_settingsPage!, "ClearDnsButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "ClearFakeIpButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "UpdateGeoButton")).IsEnabled
            || ((Button)FindSettingsControl(_settingsPage!, "RefreshProviderButton")).IsEnabled)
        {
            throw new InvalidOperationException("Remote capability restrictions were not reflected in maintenance actions.");
        }

        UpdateAppSnapshot(remoteSnapshot with { ActiveController = connectedController });
        NavigateTo(ControllerPanelPage.Proxy);

        await File.WriteAllTextAsync(
            Path.Combine(directory, "remote-freshness-checks.json"),
            JsonSerializer.Serialize(new
            {
                RemoteState = "Reconnecting",
                LastConfirmedTimestampVisible = true,
                LocalCoreActionDisabled = true,
                LocalSystemProxyActionDisabled = true,
                LocalTunActionDisabled = true,
                RemoteModeActionsDisabled = true,
                RemoteProxyActionsDisabled = true,
                RemoteRulesRefreshDisabled = true,
                RemoteConnectionCloseDisabled = true,
                RemoteLogClearDisabled = true,
                RemoteMaintenanceActionsDisabled = true,
                ConnectedRemoteActionsReenabled = true,
                RestrictedCapabilityActionsDisabled = true,
                NetworkStateChanged = false,
                TunTouched = false
            }, DiagnosticJsonOptions));

        UpdateAppSnapshot(local);
    }
}
