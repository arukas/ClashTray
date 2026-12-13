using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
        string[] sections = ["EndpointSection", "ProviderSection", "CoreUpdateSection"];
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
        endpoints.UpdateEndpointList([local, remote], local.Id, EndpointSessionState.Disconnected);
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
        await VerifyEndpointEditorTransitionsAsync(directory, page, endpoints, local, remote);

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

        Button restore = (Button)FindSettingsControl(page, "RestoreSystemProxyButton");
        ToggleSwitch proxy = (ToggleSwitch)FindSettingsControl(page, "SystemProxySwitch");
        foreach (CoreState core in new[] { CoreState.Stopped, CoreState.Running })
        {
            RuntimeSnapshot recover = sample with { Core = sample.Core with { State = core }, SystemProxy = SystemProxyState.RestoreRequired };
            page.UpdateSnapshot(CreateLocalSmokeContext(recover));
            if (restore.Visibility != Visibility.Visible || !restore.IsEnabled || proxy.IsEnabled
                || new ButtonAutomationPeer(restore).GetName() != LocalizationService.Get("MenuRestoreSystemProxy"))
            { throw new InvalidOperationException($"The settings page did not expose the system proxy restore action for {core}."); }
            page.UpdateSnapshot(CreateReadOnlySmokeContext(recover, "read-only", 3));
            if (restore.Visibility != Visibility.Collapsed || restore.IsEnabled)
            { throw new InvalidOperationException("A read-only controller exposed the local system proxy restore action."); }
        }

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
        NavigateTo(ControllerPanelPage.Proxy);
        _availableCoreUpdate = update;
        CoreUpdateBanner.IsOpen = true;
        ((IInvokeProvider)new ButtonAutomationPeer((Button)CoreUpdateBanner.ActionButton).GetPattern(PatternInterface.Invoke)).Invoke();
        await WaitForSmokeConditionAsync(() => !CoreUpdateBanner.IsOpen, "core update navigation");
        if (!ReferenceEquals(PageContent.Content, page) || _activePage != ControllerPanelPage.Settings)
        { throw new InvalidOperationException("The update banner did not navigate to the retained settings page."); }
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
            CoreUpdateDraftRetained = true, CoreUpdateResultApplied = true, LocalProxyRecoveryStates = 2,
            ReadOnlyProxyRecoveryHidden = true, NetworkStateChanged = false
        }, DiagnosticJsonOptions));
    }

    private async Task VerifyEndpointEditorTransitionsAsync(string directory, SettingsPage page, EndpointSettingsSection section,
        EndpointDescriptor local, EndpointDescriptor remote)
    {
        ListView list = (ListView)FindSettingsControl(page, "EndpointListView");
        TextBox name = (TextBox)FindSettingsControl(page, "EndpointNameBox");
        PasswordBox secret = (PasswordBox)FindSettingsControl(page, "EndpointSecretBox");
        TextBox ca = (TextBox)FindSettingsControl(page, "EndpointCustomCaBox");
        Button remove = (Button)FindSettingsControl(page, "RemoveEndpointButton");
        Dictionary<string, bool> checks = [];
        async Task<bool> ReadActionsAsync(bool canSelect, bool canTest)
        {
            if (list.Items.Count < 2 || list.Items[1] is not EndpointSettingsRow row) { return false; }
            list.ScrollIntoView(row);
            for (int attempt = 0; attempt < 12; attempt++)
            {
                RootGrid.UpdateLayout();
                Button[] buttons = VisualDescendants<Button>(list)
                    .Where(button => button.Tag is EndpointDescriptor endpoint && endpoint == row.Endpoint).ToArray();
                if (buttons.Any(button => Equals(button.Content, row.SelectLabel) && button.IsEnabled == canSelect)
                    && buttons.Any(button => Equals(button.Content, row.TestLabel) && button.IsEnabled == canTest))
                {
                    return true;
                }
                await Task.Delay(15);
            }
            return false;
        }
        foreach (bool removeSelected in new[] { false, true })
        {
            section.UpdateEndpointList([local, remote], local.Id, EndpointSessionState.Disconnected);
            list.SelectedIndex = 1;
            secret.Password = "unsaved-test-value";
            ca.Text = "unsaved-test-ca";
            if (removeSelected) { section.UpdateEndpointList([local], local.Id, EndpointSessionState.Disconnected); }
            else { list.SelectedIndex = 0; }
            checks[removeSelected ? "RemovedRowClearsEditor" : "LocalRowClearsEditor"] =
                name.Text.Length == 0 && secret.Password.Length == 0 && ca.Text.Length == 0 && !remove.IsEnabled;
        }
        EndpointDescriptor disabled = remote with { IsEnabled = false };
        section.UpdateEndpointList([local, disabled], local.Id, EndpointSessionState.Disconnected);
        checks["DisabledRowsRejectConnectAndTest"] = await ReadActionsAsync(canSelect: false, canTest: false);
        EndpointDescriptor[] catalog = [local, remote];
        AppSnapshot pageSnapshot = _runtime!.AppSnapshot with { Endpoints = catalog };
        page.UpdateSnapshot(PanelSnapshotContext.Create(pageSnapshot with
        {
            ActiveController = pageSnapshot.ActiveController with { Endpoint = remote, State = EndpointSessionState.Connected }
        }));
        checks["SelectionFollowsDisplayedSnapshot"] = list.Items.Count == 2
            && list.Items[1] is EndpointSettingsRow active && active.Endpoint == remote
            && await ReadActionsAsync(canSelect: false, canTest: true);
        foreach (EndpointSessionState state in Enum.GetValues<EndpointSessionState>())
        {
            page.UpdateSnapshot(PanelSnapshotContext.Create(pageSnapshot with
            {
                ActiveController = pageSnapshot.ActiveController with { Endpoint = remote, State = state }
            }));
            bool canRetry = state is not (EndpointSessionState.Connecting or EndpointSessionState.Connected or EndpointSessionState.Reconnecting);
            checks[$"Retry_{state}"] = await ReadActionsAsync(canRetry, canTest: true);
        }
        // Use the real save button. A second Click subscriber edits the form after the submitted command yields.
        section.RefreshEndpointList();
        list.SelectedIndex = -1;
        TextBox address = (TextBox)FindSettingsControl(page, "EndpointUriBox");
        Button save = (Button)FindSettingsControl(page, "SaveEndpointButton");
        IInvokeProvider invoke = (IInvokeProvider)new ButtonAutomationPeer(save).GetPattern(PatternInterface.Invoke);
        async Task SaveAsync(Action? whileSaving = null)
        {
            TaskCompletionSource<string?> status = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(string? message) => status.TrySetResult(message);
            void Edit(object sender, RoutedEventArgs args) => whileSaving?.Invoke();
            section.StatusChanged += Changed;
            save.Click += Edit;
            try
            {
                invoke.Invoke();
                string? message = await status.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (message != LocalizationService.Get("EndpointSaved")) { throw new InvalidOperationException("Endpoint save failed: " + message); }
            }
            finally { save.Click -= Edit; section.StatusChanged -= Changed; }
        }
        name.Text = "First draft";
        address.Text = "https://draft.example.test/";
        await SaveAsync(() => name.Text = "Second draft");
        EndpointDescriptor first = _runtime.Endpoints.Single(item => item.DisplayName == "First draft");
        checks["TypingDuringCreateKeepsTheNewRecordSelected"] = name.Text == "Second draft"
            && list.SelectedItem is EndpointSettingsRow edited && edited.Endpoint.Id == first.Id;
        if (checks["TypingDuringCreateKeepsTheNewRecordSelected"])
        {
            await SaveAsync();
            checks["NextSaveUpdatesTheSameRecord"] = _runtime.Endpoints.Single(item => item.BaseUri == first.BaseUri)
                is EndpointDescriptor updated && updated.Id == first.Id && updated.DisplayName == "Second draft";
            list.SelectedItem = list.Items.OfType<EndpointSettingsRow>().Single(item => item.Endpoint.Id == first.Id);
            name.Text = "Third draft";
            await SaveAsync(() => { list.SelectedIndex = 0; name.Text = "Other draft"; });
            checks["CompletionPreservesAnotherDraft"] = name.Text == "Other draft";
        }
        await _runtime.RemoveRemoteEndpointAsync(first.Id);
        await File.WriteAllTextAsync(Path.Combine(directory, "endpoint-editor-checks.json"), JsonSerializer.Serialize(checks, DiagnosticJsonOptions));
        if (checks.Any(entry => !entry.Value))
        {
            throw new InvalidOperationException("Endpoint editor regressions: " + string.Join(", ", checks.Where(entry => !entry.Value).Select(entry => entry.Key)));
        }
    }

    private async Task VerifySettingsDraftAsync(string directory)
    {
        SettingsPage page = _settingsPage!;
        NavigateTo(ControllerPanelPage.Settings);
        await Task.Delay(100);
        ToggleSwitch windows = (ToggleSwitch)page.FindName("StartWithWindowsSwitch");
        ToggleSwitch core = (ToggleSwitch)page.FindName("StartCoreSwitch");
        ToggleSwitch reporting = (ToggleSwitch)page.FindName("ErrorReportingSwitch");
        if (reporting.IsOn) { throw new InvalidOperationException("Error reporting must default to off."); }
        reporting.IsOn = true;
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
        TextBox input = VisualDescendants<TextBox>(port).FirstOrDefault() ?? throw new InvalidOperationException("NumberBox template input is unavailable.");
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

        string fractional = draftPort + System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + "00000000000000001";
        input.Text = fractional;
        invokeSave.Invoke();
        await Task.Delay(100);
        if (input.Text != fractional || _runtime.Settings.StartCoreAutomatically
            || status.Text != LocalizationService.Format("ErrorPortRangeFormat", LocalizationService.Get("HttpPortLabel")))
        { throw new InvalidOperationException("The visible fractional port was rounded into an integer during save."); }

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
        AppPaths paths = new(Path.Combine(directory, "user"), Path.Combine(directory, "service"));
        SettingsStore store = new(paths);
        AppSettings persisted = await store.LoadAsync();
        if (!persisted.ErrorReportingEnabled || !persisted.StartCoreAutomatically || persisted.StartWithWindows || persisted.HttpPort != draftPort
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

        AppSettings formatted = persisted with
        {
            Theme = " DaRk ", Language = " EN-us ", TunStack = " GVIsor ", LogLevel = " DeBug ",
            BypassList = " localhost;example.test "
        };
        await _runtime.UpdateSettingsAsync(AppSettingsPatch.Diff(persisted, formatted));
        page.UpdateSnapshot(CreateLocalSmokeContext(_runtime.Snapshot));
        (string Control, string Tag)[] choices = [("ThemeBox", "dark"), ("LanguageBox", "en-US"), ("TunStackBox", "gvisor"), ("LogLevelBox", "debug")];
        foreach ((string control, string tag) in choices)
        {
            ComboBox choice = (ComboBox)page.FindName(control);
            if ((choice.SelectedItem as ComboBoxItem)?.Tag?.ToString() != tag)
            { throw new InvalidOperationException($"An accepted settings value displayed the wrong choice in {control}."); }
        }
        core.IsOn = !persisted.StartCoreAutomatically;
        port.Value = persisted.HttpPort + 1;
        // Hold only the isolated settings file so the first save cannot finish until the next edits are visible.
        using (File.OpenRead(paths.SettingsFile))
        {
            invokeSave.Invoke();
            for (int attempt = 0; attempt < 10 && save.IsEnabled; attempt++) { await Task.Delay(5); }
            if (save.IsEnabled) { throw new InvalidOperationException("The desktop did not admit the pending settings save."); }
            core.IsOn = persisted.StartCoreAutomatically;
            port.Value = persisted.HttpPort;
            page.UpdateSnapshot(CreateLocalSmokeContext(_runtime.Snapshot));
        }
        await WaitForSettingsSaveAsync(save);
        AppSettings firstSave = await store.LoadAsync();
        if (firstSave.StartCoreAutomatically == persisted.StartCoreAutomatically || firstSave.HttpPort != persisted.HttpPort + 1
            || core.IsOn != persisted.StartCoreAutomatically || port.Value != persisted.HttpPort)
        { throw new InvalidOperationException("Completing a save discarded an edit made while the file was locked."); }
        invokeSave.Invoke();
        for (int attempt = 0; attempt < 100 && _runtime.Settings.HttpPort != persisted.HttpPort; attempt++) { await Task.Delay(20); }
        await WaitForSettingsSaveAsync(save);
        AppSettings secondSave = await store.LoadAsync();
        if (secondSave.StartCoreAutomatically != persisted.StartCoreAutomatically || secondSave.HttpPort != persisted.HttpPort)
        { throw new InvalidOperationException("The second settings save did not persist both later edits."); }

        if (secondSave != formatted)
        { throw new InvalidOperationException("Saving another field rewrote an untouched formatted setting."); }
        await _runtime.UpdateSettingsAsync(AppSettingsPatch.Diff(formatted, persisted));
        page.UpdateSnapshot(CreateLocalSmokeContext(_runtime.Snapshot));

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
            FractionalTailRejected = true,
            FormattedChoicesDisplayedAndRetained = true,
            EditsDuringSaveSurviveCompletion = true,
            NextSaveCommitsLaterEdits = true,
            SavedCoreStartupSurvivesReload = true,
            RecreatedPageLoadsSavedValues = true,
            WindowsStartupRegistryChanged = false,
            ManualChecks = "Windows sign-in startup and automatic core launch after sign-in were not exercised."
        }, DiagnosticJsonOptions));
        NavigateTo(ControllerPanelPage.Proxy);
    }

    private static async Task WaitForSettingsSaveAsync(Button save)
    {
        for (int attempt = 0; attempt < 150 && !save.IsEnabled; attempt++) { await Task.Delay(20); }
        if (!save.IsEnabled) { throw new TimeoutException("The settings save did not complete."); }
    }

    private async Task VerifyNetworkSwitchErrorPresentationAsync(string directory)
    {
        RuntimeSnapshot local = _runtime!.Snapshot;
        string? originalSelection = _runtime.Settings.ActiveConfigurationId;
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
        RuntimeSnapshot missing = local with { NetworkSwitch = status };
        UpdateSnapshot(missing);
        RootGrid.UpdateLayout();
        string expectedMissingTarget = LocalizationService.Format(
            "NetworkSwitchStatusErrorFormat",
            LocalizationService.Format("NetworkSwitchStatusFormat", LocalizationService.Get("NetworkSwitchStateFailed"), "Office Wi-Fi"),
            LocalizationService.Get("NetworkSwitchErrorTargetMissing"));
        status = status with
        {
            LastDecision = status.LastDecision! with { Reason = NetworkSwitchReason.ExecutionFailed },
            ErrorMessage = "Automatic switch failed.",
            ErrorCode = ErrorCode.ConfigurationSwitchFailed
        };
        RuntimeSnapshot failed = local with { NetworkSwitch = status };
        UpdateSnapshot(failed);
        RootGrid.UpdateLayout();
        UpdateSnapshot(local);
        await VerifySsidFeatureScopeAsync(directory);

        // Exercise the deferred editor separately, after measuring the actual settings page.
        NetworkRuleSettingsSection editor = new();
        editor.Initialize(_runtime, new SettingsPageCommands(_runtime));
        editor.UpdateSnapshot(missing);
        TextBlock state = (TextBlock)editor.FindName("NetworkSwitchStateText");
        if (state.Text != expectedMissingTarget)
        {
            throw new InvalidOperationException("Missing network-switch target error was not localized.");
        }
        editor.UpdateSnapshot(failed);
        string expectedExecutionFailure = LocalizationService.Format(
            "NetworkSwitchStatusErrorFormat",
            LocalizationService.Format("NetworkSwitchStatusFormat", LocalizationService.Get("NetworkSwitchStateFailed"), "Office Wi-Fi"),
            LocalizationService.Get("NetworkSwitchErrorExecution"));
        string failureText = state.Text;
        if (failureText != expectedExecutionFailure)
        {
            throw new InvalidOperationException("Network-switch execution error was not localized.");
        }

        RuntimeSnapshot after = _runtime.Snapshot;
        bool selectionPreserved = string.Equals(originalSelection, _runtime.Settings.ActiveConfigurationId, StringComparison.OrdinalIgnoreCase)
            && after.Configurations.Where(profile => profile.IsActive).Select(profile => profile.Id)
                .SequenceEqual(local.Configurations.Where(profile => profile.IsActive).Select(profile => profile.Id), StringComparer.OrdinalIgnoreCase);
        bool proxyChanged = after.SystemProxy != local.SystemProxy;
        bool tunChanged = after.Tun != local.Tun;
        if (!selectionPreserved || proxyChanged || tunChanged)
        {
            throw new InvalidOperationException("Rendering a network-switch error changed the runtime selection or capture state.");
        }
        await File.WriteAllTextAsync(
            Path.Combine(directory, "network-switch-error-checks.json"),
            JsonSerializer.Serialize(new
            {
                MissingTargetErrorCode = ErrorCode.NetworkRuleTargetMissing.ToString(),
                ExecutionFailureErrorCode = ErrorCode.ConfigurationSwitchFailed.ToString(),
                ExecutionFailureText = failureText,
                ErrorTextMatched = failureText == expectedExecutionFailure,
                CurrentConfigurationPreserved = selectionPreserved,
                NetworkStateChanged = proxyChanged || tunChanged,
                TunStateChanged = tunChanged
            }, DiagnosticJsonOptions));
    }

    private async Task VerifySsidFeatureScopeAsync(string directory)
    {
        NavigateTo(ControllerPanelPage.Settings);
        RootGrid.UpdateLayout();

        bool hasEditor = _settingsPage!.FindName("NetworkRuleSection") is not null
            || VisualDescendants<NetworkRuleSettingsSection>(_settingsPage).Any();
        if (hasEditor || NetworkRuleSettingsSection.Instances != 0
            || NetworkRuleSettingsSection.Initializations != 0 || NetworkRuleSettingsSection.SnapshotUpdates != 0
            || _runtime!.Snapshot.NetworkSwitch?.Available == true)
        {
            throw new InvalidOperationException("Settings activated the deferred Wi-Fi editor or its network source.");
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, "ssid-feature-checks.json"),
            JsonSerializer.Serialize(new
            {
                NetworkRuleSettingsSection.Instances,
                NetworkRuleSettingsSection.Initializations,
                NetworkRuleSettingsSection.SnapshotUpdates,
                SettingsCardsVisible = hasEditor,
                ReportedNetworkSourceAvailable = _runtime!.Snapshot.NetworkSwitch?.Available
            }, DiagnosticJsonOptions));
    }
}
