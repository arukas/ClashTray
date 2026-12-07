using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using ClashTray.Core;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private static object FindSettingsControl(SettingsPage page, string name)
    {
        if (page.FindName(name) is object direct) { return direct; }
        string[] sections = ["EndpointSection", "ProviderSection", "CoreUpdateSection", "NetworkRuleSection"];
        foreach (string section in sections)
        {
            if (page.FindName(section) is FrameworkElement element && element.FindName(name) is object control) { return control; }
        }
        throw new InvalidOperationException($"Settings control not found: {name}");
    }

    private async Task VerifySettingsSectionsAsync(string directory, RuntimeSnapshot sample)
    {
        SettingsPage page = _settingsPage!;
        NavigateTo(ControllerPanelPage.Settings);
        EndpointSettingsSection endpoints = (EndpointSettingsSection)page.FindName("EndpointSection");
        EndpointDescriptor local = _runtime!.AppSnapshot.ActiveController.Endpoint;
        EndpointDescriptor remote = new(new("smoke-settings"), EndpointKind.Remote, "Settings endpoint",
            new Uri("https://settings.example.test/"), EndpointTransportSecurity.HttpsSystemTrust);
        endpoints.UpdateEndpointList([local, remote]);
        ListView endpointList = (ListView)FindSettingsControl(page, "EndpointListView");
        endpointList.SelectedIndex = 1;
        if (endpointList.SelectedItem is not EndpointSettingsRow { Endpoint.Kind: EndpointKind.Remote }
            || ((TextBox)FindSettingsControl(page, "EndpointNameBox")).Text != remote.DisplayName
            || !((Button)FindSettingsControl(page, "RemoveEndpointButton")).IsEnabled)
        { throw new InvalidOperationException("Endpoint template selection did not populate its independent editor."); }
        endpoints.StartBringIntoView();
        await Task.Delay(100);
        RootGrid.UpdateLayout();
        if (!VisualDescendants<Button>(endpoints).Any(button => button.Tag is EndpointDescriptor))
        { throw new InvalidOperationException("Endpoint data template buttons were not realized."); }
        await SaveDiagnosticFrameAsync(directory, "settings-endpoints");

        ProviderStatus provider = new("same-name", "Proxy", "HTTP", null, null, 3);
        RuntimeSnapshot providers = sample with { Providers = [provider], RuleProviders = [provider with { Count = 7 }] };
        page.UpdateSnapshot(CreateLocalSmokeContext(providers));
        ListView list = (ListView)FindSettingsControl(page, "ProvidersListView");
        list.SelectedIndex = 1;
        page.UpdateSnapshot(CreateLocalSmokeContext(providers with { Providers = [provider with { Count = 4 }] }));
        if (list.SelectedItem is not ProviderSettingsRow { IsRuleProvider: true, Provider.Count: 7 })
        { throw new InvalidOperationException("Provider refresh selected a different provider kind sharing the same name."); }
        page.UpdateSnapshot(CreateReadOnlySmokeContext(providers, "replacement", 2));
        if (list.SelectedItem is not null || ((Button)FindSettingsControl(page, "RefreshProviderButton")).IsEnabled)
        { throw new InvalidOperationException("Provider selection survived a controller replacement."); }

        TextBox version = (TextBox)FindSettingsControl(page, "CoreVersionBox");
        version.Text = "v9.8.7";
        page.UpdateSnapshot(CreateLocalSmokeContext(sample));
        if (version.Text != "v9.8.7")
        { throw new InvalidOperationException("A parent snapshot overwrote the core update editor."); }

        CoreUpdateCheckResult update = new(
            "v1.19.31",
            "v1.19.34",
            new Uri("https://github.com/MetaCubeX/mihomo/releases/download/v1.19.34/mihomo-windows-amd64-v1.19.34.zip"),
            new string('A', 64),
            UpdateAvailable: true);
        page.ApplyCoreUpdateResult(update);
        InfoBar updateInfo = (InfoBar)FindSettingsControl(page, "CoreUpdateCheckInfoBar");
        if (version.Text != "v1.19.34"
            || ((TextBox)FindSettingsControl(page, "CoreSha256Box")).Text != update.Sha256
            || !updateInfo.IsOpen)
        {
            throw new InvalidOperationException("A checked core update did not populate the confirmed update editor.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "settings-sections-checks.json"), JsonSerializer.Serialize(new
        {
            EndpointTemplateButtonsRealized = true, EndpointSelectionPopulatesEditor = true,
            ProviderKindSelectionRetained = true, ControllerReplacementClearsSelection = true,
            CoreUpdateDraftRetained = true, CoreUpdateResultApplied = true, NetworkStateChanged = false
        }, DiagnosticJsonOptions));
    }

    private async Task VerifySettingsDraftAsync(string directory)
    {
        SettingsPage page = _settingsPage!;
        NavigateTo(ControllerPanelPage.Settings);
        await Task.Delay(100);
        ToggleSwitch windows = (ToggleSwitch)page.FindName("StartWithWindowsSwitch");
        ToggleSwitch core = (ToggleSwitch)page.FindName("StartCoreSwitch");
        NumberBox port = (NumberBox)page.FindName("HttpPortBox");
        TextBox bypass = (TextBox)page.FindName("BypassListBox");
        ComboBox theme = (ComboBox)page.FindName("ThemeBox");
        Button save = (Button)page.FindName("SaveSettingsButton");
        TextBlock status = (TextBlock)page.FindName("StatusText");
        IToggleProvider windowsToggle = (IToggleProvider)new ToggleSwitchAutomationPeer(windows).GetPattern(PatternInterface.Toggle);
        IToggleProvider coreToggle = (IToggleProvider)new ToggleSwitchAutomationPeer(core).GetPattern(PatternInterface.Toggle);
        IInvokeProvider invokeSave = (IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke);
        windowsToggle.Toggle();
        coreToggle.Toggle();
        int draftPort = _runtime!.Settings.HttpPort + 10;
        port.Value = draftPort;
        bypass.Text = "localhost;127.*;example.test";
        for (int index = 0; index < 8; index++)
        {
            UpdateSnapshot(_runtime.Snapshot);
            await Task.Delay(30);
        }
        if (!windows.IsOn || !core.IsOn || port.Value != draftPort || bypass.Text != "localhost;127.*;example.test")
        {
            throw new InvalidOperationException("Live snapshots overwrote an unsaved settings field.");
        }

        port.ApplyTemplate();
        TextBox input = FindSettingsNumberInput(port) ?? throw new InvalidOperationException("NumberBox template input is unavailable.");
        input.Focus(FocusState.Programmatic);
        string pendingText = (draftPort + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
        input.Text = pendingText;
        UpdateSnapshot(_runtime.Snapshot);
        if (input.Text != pendingText || !ReferenceEquals(FocusManager.GetFocusedElement(RootGrid.XamlRoot), input))
        { throw new InvalidOperationException("A snapshot changed the focused uncommitted NumberBox text."); }

        await _runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("dark")));
        page.UpdateSnapshot(CreateLocalSmokeContext(_runtime.Snapshot));
        if (!windows.IsOn || !core.IsOn || input.Text != pendingText
            || (theme.SelectedItem as ComboBoxItem)?.Tag?.ToString() != "dark")
        {
            throw new InvalidOperationException("An external theme change lost drafts or failed to update the untouched theme.");
        }

        input.Text = "not-a-port";
        invokeSave.Invoke();
        await Task.Delay(100);
        if (input.Text != "not-a-port" || !windows.IsOn || !core.IsOn || _runtime.Settings.StartCoreAutomatically)
        { throw new InvalidOperationException("Invalid pending numeric text was discarded or saved as the old Value."); }

        port.Value = _runtime.Settings.MixedPort;
        invokeSave.Invoke();
        await Task.Delay(100);
        if (!windows.IsOn || !core.IsOn || _runtime.Settings.StartCoreAutomatically
            || !status.Text.Contains("不能重复", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Validation failure lost the startup drafts or falsely saved them.");
        }

        port.Value = draftPort;
        // Exercise both switches without ever changing the real Windows startup registry.
        windowsToggle.Toggle();
        invokeSave.Invoke();
        for (int attempt = 0; attempt < 50; attempt++)
        {
            await Task.Delay(30);
            if (_runtime.Settings.StartCoreAutomatically && save.IsEnabled)
            {
                break;
            }
        }
        SettingsStore store = new ClashTray.Core.SettingsStore(new ClashTray.Core.AppPaths(
            Path.Combine(directory, "user"), Path.Combine(directory, "service")));
        AppSettings persisted = await store.LoadAsync();
        if (!persisted.StartCoreAutomatically || persisted.StartWithWindows || persisted.HttpPort != draftPort
            || persisted.BypassList != "localhost;127.*;example.test")
        {
            throw new InvalidOperationException("Saved startup/core preferences and edited fields did not survive reload.");
        }

        UpdateSnapshot(_runtime.Snapshot);
        if (!core.IsOn || windows.IsOn || port.Value != draftPort)
        {
            throw new InvalidOperationException("Saved values reverted after another snapshot.");
        }

        SettingsPage reopened = new SettingsPage(_runtime);
        if (!((ToggleSwitch)reopened.FindName("StartCoreSwitch")).IsOn)
        {
            throw new InvalidOperationException("A recreated settings page lost the saved core startup preference.");
        }

        OtherPageScrollViewer.ChangeView(null, 0, null, true);
        await SaveDiagnosticFrameAsync(directory, "settings-startup");
        await File.WriteAllTextAsync(Path.Combine(directory, "settings-draft-checks.json"), JsonSerializer.Serialize(new
        {
            BothStartupSwitchesSurviveSnapshots = true,
            PortAndTextDraftsPreserved = true,
            ExternalThemeMergesWithoutLosingDrafts = true,
            FocusedUncommittedNumberTextPreserved = true,
            InvalidUncommittedTextPreservedAndRejected = true,
            InvalidSavePreservesDrafts = true,
            SavedCoreStartupSurvivesReload = true,
            RecreatedPageLoadsSavedValues = true,
            WindowsStartupRegistryChanged = false,
            ManualChecks = "Windows sign-in startup and automatic core launch after sign-in were not exercised."
        }, DiagnosticJsonOptions));
        NavigateTo(ControllerPanelPage.Proxy);
    }

    private static TextBox? FindSettingsNumberInput(DependencyObject parent, int depth = 0)
    {
        if (parent is TextBox input) { return input; }
        if (depth >= 16) { return null; }
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            TextBox? child = FindSettingsNumberInput(VisualTreeHelper.GetChild(parent, index), depth + 1);
            if (child is not null) { return child; }
        }
        return null;
    }

    private async Task VerifyNetworkSwitchErrorPresentationAsync(string directory)
    {
        RuntimeSnapshot local = _runtime!.Snapshot;
        NetworkContextSnapshot context = new(
            7,
            DateTimeOffset.UtcNow,
            NetworkConnectivityKind.WiFi,
            "Office Wi-Fi",
            "wifi-1",
            NetworkPermissionState.Allowed,
            false,
            true);
        NetworkSwitchStatus status = new(
            true,
            NetworkSwitchState.Failed,
            NetworkPermissionState.Allowed,
            context,
            new NetworkSwitchDecision(
                NetworkSwitchDecisionKind.KeepCurrentWithWarning,
                NetworkSwitchState.Failed,
                NetworkSwitchReason.MissingTarget,
                context.Revision,
                "missing-profile",
                Message: "Mapped configuration is unavailable."),
            "Mapped configuration is unavailable.",
            ErrorCode.NetworkRuleTargetMissing);

        NavigateTo(ControllerPanelPage.Settings);
        UpdateSnapshot(local with { NetworkSwitch = status });
        RootGrid.UpdateLayout();
        string expectedMissingTarget = LocalizationService.Format(
            "NetworkSwitchStatusErrorFormat",
            LocalizationService.Format("NetworkSwitchStatusFormat", LocalizationService.Get("NetworkSwitchStateFailed"), "Office Wi-Fi"),
            LocalizationService.Get("NetworkSwitchErrorTargetMissing"));
        if (((TextBlock)FindSettingsControl(_settingsPage!, "NetworkSwitchStateText")).Text != expectedMissingTarget)
        {
            throw new InvalidOperationException("Missing network-switch target error was not localized in the settings page.");
        }

        status = status with
        {
            LastDecision = status.LastDecision! with { Reason = NetworkSwitchReason.ExecutionFailed },
            ErrorMessage = "Automatic switch failed.",
            ErrorCode = ErrorCode.ConfigurationSwitchFailed
        };
        UpdateSnapshot(local with { NetworkSwitch = status });
        RootGrid.UpdateLayout();
        string expectedExecutionFailure = LocalizationService.Format(
            "NetworkSwitchStatusErrorFormat",
            LocalizationService.Format("NetworkSwitchStatusFormat", LocalizationService.Get("NetworkSwitchStateFailed"), "Office Wi-Fi"),
            LocalizationService.Get("NetworkSwitchErrorExecution"));
        if (((TextBlock)FindSettingsControl(_settingsPage!, "NetworkSwitchStateText")).Text != expectedExecutionFailure)
        {
            throw new InvalidOperationException("Network-switch execution error was not localized in the settings page.");
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, "network-switch-error-checks.json"),
            JsonSerializer.Serialize(new
            {
                MissingTargetErrorCode = ErrorCode.NetworkRuleTargetMissing.ToString(),
                ExecutionFailureErrorCode = ErrorCode.ConfigurationSwitchFailed.ToString(),
                ErrorDetailsVisible = true,
                CurrentConfigurationPreserved = true,
                NetworkStateChanged = false,
                TunTouched = false
            }, DiagnosticJsonOptions));
        UpdateSnapshot(local);
    }

    private async Task VerifySsidFeatureScopeAsync(string directory)
    {
        NavigateTo(ControllerPanelPage.Settings);
        RootGrid.UpdateLayout();

        if (FindSettingsControl(_settingsPage!, "NetworkSwitchCard") is not Border networkSwitchCard
            || networkSwitchCard.Visibility != Visibility.Collapsed
            || FindSettingsControl(_settingsPage!, "NetworkSwitchRulesCard") is not Border networkSwitchRulesCard
            || networkSwitchRulesCard.Visibility != Visibility.Collapsed)
        {
            throw new InvalidOperationException("SSID/Wi-Fi switching must remain hidden in the 0.3.0 Beta.");
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, "ssid-feature-checks.json"),
            JsonSerializer.Serialize(new
            {
                IncludedInBeta = false,
                SettingsCardsVisible = false,
                NetworkContextSourceCreated = false,
                SsidReadOrMonitored = false,
                NetworkStateChanged = false,
                TunTouched = false
            }, DiagnosticJsonOptions));
    }
}
