using ClashTray.Contracts;
using ClashTray.Core;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Windows.Storage.Pickers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using System.Reflection;

namespace ClashTray.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WinUI owns this Window lifetime. AllowClose explicitly disposes the reusable page controls before the window is closed; transient page Unloaded only cancels pending searches.")]
public sealed partial class MainWindow : Window
{
    private enum PanelPage
    {
        Proxy,
        Rules,
        Connections,
        Logs,
        Settings
    }

    private readonly App _app;
    private TrayIconService? _trayIcon;
    private ClashTrayRuntime? _runtime;
    private ProxyPage? _proxyPage;
    private RulesPage? _rulesPage;
    private ConnectionsPage? _connectionsPage;
    private LogsPage? _logsPage;
    private SettingsPage? _settingsPage;
    private IntPtr _windowHandle;
    private bool _isPinned;
    private bool _isVisible;
    private bool _allowClose;
    private string? _selectedConfigurationId;
    private AppWindow? _appWindow;
    private bool _updatingThemeControls;
    private bool _pageRefreshInProgress;
    private bool _pageRefreshRequested;
    private long _pageRefreshRevision;
    private bool _configurationSelectionInProgress;
    private bool _coreUpdateCheckStarted;
    private CoreUpdateCheckResult? _availableCoreUpdate;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "Cancelled during AllowClose; the background check may still hold the token while it unwinds.")]
    private readonly CancellationTokenSource _coreUpdateCheckCancellation = new();
    private PanelPage _activePage = PanelPage.Proxy;
    private PanelSnapshotContext? _snapshotContext;
    private EndpointKind _activeEndpointKind => _snapshotContext?.Controller.Endpoint.Kind ?? EndpointKind.Local;
    private EndpointCommandTarget? _activeCommandTarget => _snapshotContext?.CommandTarget;
    private TrafficSampleBuffer _trafficHistory = new();
    private string? _trafficControllerIdentity;
    private EndpointSessionState _activeEndpointState => _snapshotContext?.Controller.State ?? EndpointSessionState.Disconnected;
    private DateTimeOffset? _activeControllerLastConfirmedAt => _snapshotContext?.Controller.LastConfirmedAt;
    private string _activeEndpointDisplayName => _snapshotContext?.Controller.Endpoint.DisplayName ?? EndpointId.Local.Value;
    private EndpointCapability _activeEndpointCapabilities => _snapshotContext?.ControllerCapabilities ?? EndpointCapability.None;
    private ErrorCode _activeControllerErrorCode => _snapshotContext?.Controller.ErrorCode ?? ErrorCode.None;

    private bool ActiveControllerWritable => _snapshotContext?.ControllerWritable == true;

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        InitializeThemeTracking();
        _windowHandle = WindowNative.GetWindowHandle(this);
    }

    internal void Initialize(TrayIconService trayIcon, ClashTrayRuntime runtime)
    {
        _trayIcon = trayIcon;
        _runtime = runtime;
        _windowHandle = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_windowHandle));
        _appWindow.Closing += AppWindow_Closing;
        _appWindow.Changed += AppWindow_Changed;
        ApplyFlyoutWindowStyle();
        _proxyPage = new ProxyPage(runtime);
        _rulesPage = new RulesPage(runtime);
        _connectionsPage = new ConnectionsPage(runtime);
        _logsPage = new LogsPage(runtime);
        _settingsPage = new SettingsPage(runtime);
        ProxyPageContent.Content = _proxyPage;
        ApplyTheme(runtime.Settings.Theme);
        NavigateTo(PanelPage.Proxy);
        UpdateAppSnapshot(runtime.AppSnapshot);
    }

    public void HandleDeactivation()
    {
        if (_isVisible && !_isPinned)
        {
            HidePanel();
        }
    }

    public void TogglePanel()
    {
        if (CanRenderPanel)
        {
            HidePanel();
        }
        else
        {
            ShowPanel();
        }
    }

    public void ShowPanel()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            _windowHandle = WindowNative.GetWindowHandle(this);
        }

        bool wasMinimized = NativeMethods.IsIconic(_windowHandle);
        if (wasMinimized)
        {
            NativeMethods.ShowWindow(_windowHandle, NativeMethods.SW_RESTORE);
        }

        // A minimized pinned window already has user-selected restore bounds.
        if (!_isPinned || !wasMinimized)
        {
            NativeMethods.Rect trayRect = GetTrayRect();
            nint monitor = NativeMethods.MonitorFromRect(ref trayRect, NativeMethods.MONITOR_DEFAULTTONEAREST);
            NativeMethods.MonitorInfo info = new NativeMethods.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }

            uint dpi = NativeMethods.GetDpiForMonitor(monitor, 0, out uint monitorDpi, out _) == 0
                ? monitorDpi : NativeMethods.GetDpiForWindow(_windowHandle);
            ScreenBounds bounds = FlyoutPlacement.Calculate(
                new(info.Monitor.Left, info.Monitor.Top, info.Monitor.Width, info.Monitor.Height),
                new(info.Work.Left, info.Work.Top, info.Work.Width, info.Work.Height), dpi == 0 ? 1 : dpi / 96d);
            NativeMethods.SetWindowPos(
                _windowHandle,
                _isPinned ? IntPtr.Zero : new IntPtr(-1),
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }

        NativeMethods.ShowWindow(_windowHandle, NativeMethods.SW_SHOW);
        _isVisible = true;
        NativeMethods.SetForegroundWindow(_windowHandle);
        UpdatePanelRefreshContext();
    }

    public void HidePanel()
    {
        ResetLogoClicks();
        if (_windowHandle != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(_windowHandle, NativeMethods.SW_HIDE);
        }

        _isVisible = false;
        _pageRefreshRequested = false;
        UpdatePanelRefreshContext();
    }

    public void AllowClose()
    {
        _allowClose = true;
        _pageRefreshRequested = false;
        _coreUpdateCheckCancellation.Cancel();
        UpdatePanelRefreshContext();
        if (_appWindow is not null)
        {
            _appWindow.Changed -= AppWindow_Changed;
        }
        _connectionsPage?.Dispose();
        _logsPage?.Dispose();
        _rulesPage?.Dispose();
        StopThemeTracking();
    }

    public void UpdateAppSnapshot(AppSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!CanRenderPanel)
        {
            UpdatePanelRefreshContext();
            return;
        }

        RenderSnapshot(PanelSnapshotContext.Create(snapshot));
    }

    private void RenderSnapshot(PanelSnapshotContext context)
    {
        _snapshotContext = context;
        RuntimeSnapshot snapshot = context.Pages;
        ApplyTheme(_runtime?.Settings.Theme ?? "system");
        CoreStatus core = snapshot.Core;
        bool localController = _activeEndpointKind == EndpointKind.Local;
        bool controllerWritable = localController
            || _activeEndpointState == EndpointSessionState.Connected;
        bool canSwitchMode = controllerWritable
            && HasActiveEndpointCapability(EndpointCapability.SwitchMode);
        bool coreBusy = core.State is CoreState.Validating
            or CoreState.Starting
            or CoreState.Stopping
            or CoreState.Restarting;
        CoreActionButton.IsEnabled = localController && !coreBusy;
        bool coreRunning = core.State == CoreState.Running;
        RuleModeButton.IsEnabled = coreRunning && canSwitchMode;
        GlobalModeButton.IsEnabled = coreRunning && canSwitchMode;
        DirectModeButton.IsEnabled = coreRunning && canSwitchMode;
        string? modeTooltip = canSwitchMode
            ? null
            : controllerWritable
                ? LocalizationService.Get("RemoteControllerCapabilityUnavailable")
                : LocalizationService.Get("RemoteControllerReadOnly");
        ToolTipService.SetToolTip(RuleModeButton, modeTooltip);
        ToolTipService.SetToolTip(GlobalModeButton, modeTooltip);
        ToolTipService.SetToolTip(DirectModeButton, modeTooltip);
        RuleModeButton.IsChecked = coreRunning && core.Mode == ProxyMode.Rule;
        GlobalModeButton.IsChecked = coreRunning && core.Mode == ProxyMode.Global;
        DirectModeButton.IsChecked = coreRunning && core.Mode == ProxyMode.Direct;
        CoreStateText.Text = localController
            ? FormatCoreState(core.State)
            : FormatEndpointState(_activeEndpointState);
        CoreActionButtonIcon.Glyph = core.State == CoreState.Running ? "\uF305" : "\uE768";
        ToolTipService.SetToolTip(
            CoreActionButton,
            !localController
                ? LocalizationService.Get("RemoteCoreActionUnavailable")
                : core.State == CoreState.Running
                    ? LocalizationService.Get("ToolTipRestartCore")
                    : LocalizationService.Get("ToolTipStartCore"));
        ApplyStatusTone(localController
            ? PanelStatusPresentation.CoreTone(core.State)
            : PanelStatusPresentation.EndpointTone(_activeEndpointState));
        string appVersion = PanelDisplayFormatting.NormalizeInformationalVersion(
            typeof(MainWindow)
                .Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion
                ?? "0.0.0-dev");
        CoreVersionText.Text = string.IsNullOrWhiteSpace(core.Version)
            ? LocalizationService.Format("CoreVersionIdleFormat", appVersion)
            : LocalizationService.Format("CoreVersionRunningFormat", core.Version, appVersion);
        bool dashboardAvailable = localController && coreRunning && _runtime?.DashboardAvailable == true;
        int? runtimeControllerPort = _runtime?.ActiveRuntimeBinding is { ControllerReady: true } binding
            ? binding.ControllerPort
            : null;
        ControllerEndpointButton.Content = !localController
            ? LocalizationService.Format(
                "ControllerRemoteFormat",
                _activeEndpointDisplayName)
            : coreRunning && runtimeControllerPort is int controllerPort
                ? $"127.0.0.1:{controllerPort}/ui/"
                : LocalizationService.Get("ControllerCoreNotRunning");
        ControllerEndpointButton.IsEnabled = localController && coreRunning && runtimeControllerPort is not null;
        ToolTipService.SetToolTip(
            ControllerEndpointButton,
            !localController
                ? LocalizationService.Get("ControllerRemoteNotAvailable")
                : !coreRunning
                ? LocalizationService.Get("ToolTipControllerNeedsCore")
                : dashboardAvailable
                    ? LocalizationService.Get("ToolTipControllerOpenDashboard")
                    : LocalizationService.Get("ToolTipControllerMissingDashboard"));
        if (localController)
        {
            ControllerFreshnessText.Visibility = Visibility.Collapsed;
            ControllerFreshnessText.Text = string.Empty;
        }
        else
        {
            ControllerFreshnessText.Visibility = Visibility.Visible;
            ControllerFreshnessText.Text = _activeControllerLastConfirmedAt is DateTimeOffset confirmedAt
                ? LocalizationService.Format(
                    "ControllerLastConfirmedFormat",
                    confirmedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                : LocalizationService.Get("ControllerNoConfirmedData");
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ControllerEndpointButton,
            !localController
                ? LocalizationService.Get("ControllerRemoteNotAvailable")
                : dashboardAvailable
                    ? LocalizationService.Get("AutomationOpenDashboard")
                    : LocalizationService.Get("AutomationOpenOrCopyController"));
        ConnectionCountText.Text = core.ConnectionCount.ToString(CultureInfo.InvariantCulture);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(
            TrafficGraph,
            core.TrafficAvailable
                ? LocalizationService.Format(
                    "TrafficGraphSummaryFormat",
                    FormatRate(core.UploadBytesPerSecond),
                    FormatRate(core.DownloadBytesPerSecond))
                : LocalizationService.Get("TrafficUnavailable"));
        MemoryText.Text = core.MemoryAvailable ? FormatBytes(core.MemoryBytes) : LocalizationService.Get("MemoryUnavailable");
        ConfigurationText.Text = core.ConfigurationName ?? snapshot.Configurations.FirstOrDefault(c => c.IsActive)?.Name ?? LocalizationService.Get("ConfigImportPrompt");
        ErrorBanner.Message = FormatDisplayedError(
            localController ? ErrorCode.None : _activeControllerErrorCode,
            snapshot.ErrorMessage ?? core.ErrorMessage);
        ErrorBanner.IsOpen = !string.IsNullOrEmpty(ErrorBanner.Message);
        DownloadText.Text = FormatRate(core.DownloadBytesPerSecond);
        UploadText.Text = FormatRate(core.UploadBytesPerSecond);
        TotalTrafficText.Text = core.TrafficAvailable
            ? LocalizationService.Format("TotalTrafficFormat", FormatBytes(core.UploadBytes), FormatBytes(core.DownloadBytes))
            : LocalizationService.Get("TotalTrafficUnavailable");
        string trafficControllerIdentity = context.ControllerIdentity;
        if (!string.Equals(_trafficControllerIdentity, trafficControllerIdentity, StringComparison.Ordinal))
        {
            _trafficControllerIdentity = trafficControllerIdentity;
            _trafficHistory.Reset();
            DrawTraffic();
        }

        if (!core.TrafficAvailable)
        {
            if (_trafficHistory.Count > 0)
            {
                _trafficHistory.Reset();
                DrawTraffic();
            }
        }
        else if (_trafficHistory.TryAdd(core.UploadBytesPerSecond, core.DownloadBytesPerSecond))
        {
            DrawTraffic();
        }

        AppSettings? settings = _runtime?.Settings;
        if (settings is not null)
        {
            HttpEndpointButton.Content = $"HTTP {settings.HttpPort}";
            HttpEndpointButton.Tag = $"127.0.0.1:{settings.HttpPort}";
            MixedEndpointButton.Content = $"Mixed {settings.MixedPort}";
            MixedEndpointButton.Tag = $"127.0.0.1:{settings.MixedPort}";
        }

        string? activeConfigurationId = snapshot.Configurations
            .FirstOrDefault(configuration => configuration.IsActive)
            ?.Id;
        bool configurationItemsChanged = ConfigurationsComboBox.Items.Count != snapshot.Configurations.Count;
        if (!configurationItemsChanged)
        {
            for (int index = 0; index < snapshot.Configurations.Count; index++)
            {
                ConfigurationProfile configuration = snapshot.Configurations[index];
                if (ConfigurationsComboBox.Items[index] is not ComboBoxItem item
                    || !string.Equals(item.Tag as string, configuration.Id, StringComparison.Ordinal)
                    || !string.Equals(item.Content as string, configuration.Name, StringComparison.Ordinal))
                {
                    configurationItemsChanged = true;
                    break;
                }
            }
        }

        if (configurationItemsChanged)
        {
            ConfigurationsComboBox.SelectionChanged -= ConfigurationsComboBox_SelectionChanged;
            ConfigurationsComboBox.Items.Clear();
            foreach (ConfigurationProfile configuration in snapshot.Configurations)
            {
                ConfigurationsComboBox.Items.Add(new ComboBoxItem
                {
                    Content = configuration.Name,
                    Tag = configuration.Id
                });
            }

            ConfigurationsComboBox.SelectionChanged += ConfigurationsComboBox_SelectionChanged;
        }

        if (!_configurationSelectionInProgress)
        {
            _selectedConfigurationId = activeConfigurationId
                ?? snapshot.Configurations.FirstOrDefault(configuration =>
                    string.Equals(configuration.Id, _selectedConfigurationId, StringComparison.OrdinalIgnoreCase))?.Id;
            ComboBoxItem? selectedItem = ConfigurationsComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _selectedConfigurationId, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(ConfigurationsComboBox.SelectedItem, selectedItem))
            {
                ConfigurationsComboBox.SelectionChanged -= ConfigurationsComboBox_SelectionChanged;
                ConfigurationsComboBox.SelectedItem = selectedItem;
                ConfigurationsComboBox.SelectionChanged += ConfigurationsComboBox_SelectionChanged;
            }
        }

        UpdateSubscriptionSchedule(snapshot);
        UpdateActivePage(context);
    }

    private void UpdateSubscriptionSchedule(RuntimeSnapshot snapshot)
    {
        SubscriptionScheduleInfo? schedule = snapshot.SubscriptionSchedules?
            .FirstOrDefault(item => string.Equals(
                item.ProfileId,
                _selectedConfigurationId,
                StringComparison.OrdinalIgnoreCase));
        if (schedule is null)
        {
            SubscriptionSchedulePanel.Visibility = Visibility.Collapsed;
            SubscriptionScheduleText.Text = string.Empty;
            SubscriptionFailureText.Text = string.Empty;
            return;
        }

        string lastSuccess = schedule.LastSuccessAt is DateTimeOffset success
            ? success.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : LocalizationService.Get("SubscriptionNeverRefreshed");
        string nextRefresh = schedule.NextRefreshAt is DateTimeOffset next
            ? next.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : LocalizationService.Get("SubscriptionRefreshDueNow");
        SubscriptionSchedulePanel.Visibility = Visibility.Visible;
        SubscriptionScheduleText.Text = LocalizationService.Format(
            "SubscriptionScheduleFormat",
            lastSuccess,
            nextRefresh);
        if (!string.IsNullOrWhiteSpace(schedule.LastFailureReason))
        {
            string failureTime = schedule.LastFailureAt is DateTimeOffset failed
                ? failed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : LocalizationService.Get("SubscriptionFailureTimeUnknown");
            SubscriptionFailureText.Text = LocalizationService.Format(
                "SubscriptionFailureFormat",
                failureTime,
                schedule.LastFailureReason);
            SubscriptionFailureText.Visibility = Visibility.Visible;
        }
        else
        {
            SubscriptionFailureText.Text = string.Empty;
            SubscriptionFailureText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateActivePage(PanelSnapshotContext context)
    {
        switch (_activePage)
        {
            case PanelPage.Proxy: _proxyPage?.UpdateSnapshot(context); break;
            case PanelPage.Rules: _rulesPage?.UpdateSnapshot(context); break;
            case PanelPage.Connections: _connectionsPage?.UpdateSnapshot(context); break;
            case PanelPage.Logs: _logsPage?.UpdateSnapshot(context); break;
            case PanelPage.Settings: _settingsPage?.UpdateSnapshot(context); break;
        }
    }

    private bool HasActiveEndpointCapability(EndpointCapability capability) =>
        EndpointCapabilityPolicy.Allows(ActiveControllerWritable, _activeEndpointCapabilities, capability);

    public void ShowError(string message)
    {
        ShowMessage(message, InfoBarSeverity.Error);
    }

    private void ShowMessage(string message, InfoBarSeverity severity)
    {
        ErrorBanner.Severity = severity;
        ErrorBanner.Message = ErrorSanitizer.Sanitize(message);
        ErrorBanner.IsOpen = true;
    }

    internal async Task ImportLocalConfigurationAsync()
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            FileOpenPicker picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".yaml");
            picker.FileTypeFilter.Add(".yml");
            InitializeWithWindow.Initialize(picker, _windowHandle);
            StorageFile file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            await _runtime.ImportLocalConfigurationAsync(file.Path);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    internal async Task ImportSubscriptionAsync()
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            TextBox urlBox = new TextBox
            {
                PlaceholderText = LocalizationService.Get("DialogSubscriptionUrlPlaceholder"),
                MinWidth = 320
            };
            InfoBar validation = new InfoBar
            {
                Severity = InfoBarSeverity.Error,
                IsClosable = false,
                IsOpen = false,
                Margin = new Thickness(0, 4, 0, 0)
            };
            TextBox nameBox = new TextBox { PlaceholderText = LocalizationService.Get("DialogOptionalNamePlaceholder"), Margin = new Thickness(0, 8, 0, 0) };
            StackPanel content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = LocalizationService.Get("DialogSubscriptionUrlLabel") },
                    urlBox,
                    validation,
                    nameBox
                }
            };
            ContentDialog dialog = new ContentDialog
            {
                Title = LocalizationService.Get("DialogAddSubscriptionTitle"),
                Content = content,
                PrimaryButtonText = LocalizationService.Get("DialogAdd"),
                CloseButtonText = LocalizationService.Get("DialogCancel"),
                XamlRoot = RootGrid.XamlRoot
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (SubscriptionImportInput.TryParseUri(urlBox.Text, out Uri? parsed))
                {
                    dialog.Tag = parsed;
                    validation.IsOpen = false;
                    return;
                }

                validation.Message = LocalizationService.Get("DialogSubscriptionUrlInvalid");
                validation.IsOpen = true;
                args.Cancel = true;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Tag is not Uri uri)
            {
                return;
            }

            await _runtime.ImportSubscriptionAsync(uri, string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim());
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    internal void StartCoreUpdateCheck()
    {
        if (_coreUpdateCheckStarted)
        {
            return;
        }

        _coreUpdateCheckStarted = true;
        _ = CheckForCoreUpdateOnStartupAsync();
    }

    private async Task CheckForCoreUpdateOnStartupAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _coreUpdateCheckCancellation.Token);
            if (_allowClose || _runtime is null)
            {
                return;
            }

            CoreUpdateCheckResult result = await _runtime.CheckForCoreUpdateAsync(
                _coreUpdateCheckCancellation.Token);
            if (!result.UpdateAvailable || _allowClose)
            {
                return;
            }

            _availableCoreUpdate = result;
            string title = LocalizationService.Format(
                "CoreUpdateAvailableTitleFormat",
                result.LatestVersion);
            string message = result.InstalledVersion is null
                ? LocalizationService.Format("CoreUpdateNoCoreFormat", result.LatestVersion)
                : LocalizationService.Format(
                    "CoreUpdateBannerMessageFormat",
                    result.InstalledVersion,
                    result.LatestVersion);
            CoreUpdateBanner.Title = title;
            CoreUpdateBanner.Message = message;
            CoreUpdateBanner.IsOpen = true;
            if (!CanRenderPanel)
            {
                _trayIcon?.ShowInfo(title, message);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or TimeoutException or IOException or ObjectDisposedException)
        {
            // CoreUpdateCheckAsync records the bounded diagnostic. An automatic
            // check must not interrupt startup; a manual check surfaces the error.
        }
    }

    private void CoreUpdateBannerAction_Click(object sender, RoutedEventArgs e)
    {
        if (_availableCoreUpdate is null)
        {
            return;
        }

        NavigateTo(PanelPage.Settings);
        _settingsPage?.ApplyCoreUpdateResult(_availableCoreUpdate);
        CoreUpdateBanner.IsOpen = false;
    }

    private void ApplyFlyoutWindowStyle()
    {
        long extendedStyle = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
        extendedStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        extendedStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE, new IntPtr(extendedStyle));
        ApplyWindowMode();
    }

    private void ApplyWindowMode()
    {
        if (_windowHandle == IntPtr.Zero)
        {
            return;
        }

        long style = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_STYLE).ToInt64();
        long extendedStyle = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
        if (_isPinned)
        {
            style |= NativeMethods.WS_CAPTION | NativeMethods.WS_SYSMENU | NativeMethods.WS_THICKFRAME | NativeMethods.WS_MINIMIZEBOX;
            extendedStyle &= ~NativeMethods.WS_EX_TOOLWINDOW;
            extendedStyle |= NativeMethods.WS_EX_APPWINDOW;
        }
        else
        {
            style &= ~(NativeMethods.WS_CAPTION | NativeMethods.WS_SYSMENU | NativeMethods.WS_THICKFRAME | NativeMethods.WS_MINIMIZEBOX);
            extendedStyle |= NativeMethods.WS_EX_TOOLWINDOW;
            extendedStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        }

        NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_STYLE, new IntPtr(style));
        NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE, new IntPtr(extendedStyle));
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int corners = 2;
            int cornerResult = NativeMethods.DwmSetWindowAttribute(_windowHandle, 33, ref corners, sizeof(int));
            if (cornerResult < 0)
            {
                System.Diagnostics.Debug.WriteLine($"Rounded window corners unavailable: {cornerResult:X8}");
            }
        }
        NativeMethods.SetWindowPos(
            _windowHandle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    private NativeMethods.Rect GetTrayRect()
    {
        if (_trayIcon?.TryGetIconRect(out NativeMethods.Rect rect) == true)
        {
            return rect;
        }

        NativeMethods.GetCursorPos(out NativeMethods.Point point);
        return new NativeMethods.Rect
        {
            Left = point.X - 8,
            Top = point.Y - 8,
            Right = point.X + 8,
            Bottom = point.Y + 8
        };
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        PinButtonIcon.Glyph = "\uE718";
        ToolTipService.SetToolTip(PinButton, _isPinned ? LocalizationService.Get("ToolTipUnpinWindow") : LocalizationService.Get("ToolTipPinWindow"));
        ApplyWindowMode();
        if (!_isPinned)
        {
            ShowPanel();
        }
    }

    private async void CoreActionButton_Click(object sender, RoutedEventArgs e) => await _app.ToggleCoreAsync();

    private async void RuleModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Rule);

    private async void GlobalModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Global);

    private async void DirectModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Direct);

    private async Task SetModeAsync(ProxyMode mode)
    {
        if (!ActiveControllerWritable || !HasActiveEndpointCapability(EndpointCapability.SwitchMode))
        {
            return;
        }

        await _app.SetModeAsync(mode, _activeCommandTarget);
    }

    private async void ImportLocalButton_Click(object sender, RoutedEventArgs e) => await ImportLocalConfigurationAsync();

    private async void ImportSubscriptionButton_Click(object sender, RoutedEventArgs e) => await ImportSubscriptionAsync();

    private async void RefreshConfigurationButton_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationProfile? selected = GetSelectedConfiguration();
        if (selected is not null && _runtime is not null)
        {
            try
            {
                await _runtime.ReloadConfigurationAsync(selected);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
        }
    }

    private async void DeleteConfigurationButton_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationProfile? selected = GetSelectedConfiguration();
        if (selected is not null && _runtime is not null)
        {
            try
            {
                ContentDialog dialog = new ContentDialog
                {
                    Title = LocalizationService.Get("DialogDeleteConfigTitle"),
                    Content = selected.IsActive
                        ? LocalizationService.Format("DialogDeleteConfigActiveFormat", selected.Name)
                        : LocalizationService.Format("DialogDeleteConfigFormat", selected.Name),
                    PrimaryButtonText = LocalizationService.Get("DialogDelete"),
                    CloseButtonText = LocalizationService.Get("DialogCancel"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = RootGrid.XamlRoot
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                {
                    return;
                }

                await _runtime.DeleteConfigurationAsync(selected);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
        }
    }

    private async void ConfigurationsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ConfigurationsComboBox.SelectedItem is ComboBoxItem { Tag: string id } && _runtime is not null)
        {
            _selectedConfigurationId = id;
            _configurationSelectionInProgress = true;
            try
            {
                await _runtime.SetActiveConfigurationAsync(id);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
            finally
            {
                _configurationSelectionInProgress = false;
            }
        }
    }

    private ConfigurationProfile? GetSelectedConfiguration()
    {
        string? id = (ConfigurationsComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return _runtime?.Snapshot.Configurations.FirstOrDefault(configuration => configuration.Id == id);
    }

    private void ProxyPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PanelPage.Proxy);

    private void RulesPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PanelPage.Rules);

    private void ConnectionsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PanelPage.Connections);

    private void LogsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PanelPage.Logs);

    private void SettingsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(PanelPage.Settings);

    private async void QuitButton_Click(object sender, RoutedEventArgs e) => await _app.RequestQuitEnsuringExitAsync();

    private void CopyEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string endpoint })
        {
            return;
        }

        DataPackage package = new DataPackage();
        package.SetText(endpoint);
        Clipboard.SetContent(package);
    }

    private async void ControllerEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null
            || _runtime.Snapshot.Core.State != CoreState.Running
            || _runtime.ActiveRuntimeBinding is not { ControllerReady: true } binding)
        {
            return;
        }

        try
        {
            Uri controllerUri = new Uri($"http://127.0.0.1:{binding.ControllerPort}/");
            if (!_runtime.DashboardAvailable)
            {
                DataPackage package = new DataPackage();
                package.SetText(controllerUri.ToString());
                Clipboard.SetContent(package);
                ShowMessage(LocalizationService.Get("MessageDashboardMissingCopied"), InfoBarSeverity.Informational);
                return;
            }

            Uri dashboardUri = new Uri(controllerUri, "ui/");
            if (!await Launcher.LaunchUriAsync(dashboardUri))
            {
                ShowError(LocalizationService.Get("ErrorOpenDashboard"));
            }
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            _appWindow?.Closing -= AppWindow_Closing;
            return;
        }

        args.Cancel = true;
        HidePanel();
    }

    private void NavigateTo(PanelPage target)
    {
        UIElement? page = target switch
        {
            PanelPage.Proxy => _proxyPage,
            PanelPage.Rules => _rulesPage,
            PanelPage.Connections => _connectionsPage,
            PanelPage.Logs => _logsPage,
            PanelPage.Settings => _settingsPage,
            _ => null
        };
        _activePage = target;
        bool isDashboard = target == PanelPage.Proxy;
        bool isListPage = target is PanelPage.Rules or PanelPage.Connections or PanelPage.Logs;
        DashboardScrollViewer.Visibility = isDashboard ? Visibility.Visible : Visibility.Collapsed;
        OtherPageHost.Visibility = isDashboard ? Visibility.Collapsed : Visibility.Visible;
        OtherPageScrollViewer.Visibility = isDashboard || isListPage
            ? Visibility.Collapsed
            : Visibility.Visible;
        ListPageContent.Visibility = isListPage ? Visibility.Visible : Visibility.Collapsed;
        if (page is not null && !isDashboard)
        {
            if (isListPage)
            {
                ListPageContent.Content = page;
            }
            else
            {
                PageContent.Content = page;
            }
        }

        ProxyPageButton.IsChecked = isDashboard;
        RulesPageButton.IsChecked = target == PanelPage.Rules;
        ConnectionsPageButton.IsChecked = target == PanelPage.Connections;
        LogsPageButton.IsChecked = target == PanelPage.Logs;
        SettingsPageButton.IsChecked = target == PanelPage.Settings;
        UpdatePanelRefreshContext();

        if (CanRenderPanel && _snapshotContext is not null)
        {
            // Keep the currently projected endpoint when navigating. Using
            // _runtime.Snapshot here would replace a remote projection with
            // the local device snapshot until the next remote refresh.
            UpdateActivePage(_snapshotContext);
        }
    }

    private bool CanRenderPanel => !_allowClose && _isVisible
        && _windowHandle != IntPtr.Zero
        && NativeMethods.IsWindowVisible(_windowHandle)
        && !NativeMethods.IsIconic(_windowHandle);

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidVisibilityChange || args.DidPresenterChange || args.DidSizeChange)
        {
            UpdatePanelRefreshContext();
        }
    }

    private void UpdatePanelRefreshContext()
    {
        bool visible = CanRenderPanel;
        ControllerPanelPage page = _activePage switch
        {
            PanelPage.Rules => ControllerPanelPage.Rules,
            PanelPage.Connections => ControllerPanelPage.Connections,
            PanelPage.Logs => ControllerPanelPage.Logs,
            PanelPage.Settings => ControllerPanelPage.Settings,
            _ => ControllerPanelPage.Proxy
        };
        if (_runtime?.SetPanelRefreshContext(visible, page) != true || !visible)
        {
            return;
        }

#if DEBUG
        // Synthetic smoke snapshots are supplied by the diagnostic flow; do not
        // replace them with the uninitialized runtime or request live API data.
        if (_capturingSyntheticSmoke)
        {
            return;
        }
#endif

        UpdateAppSnapshot(_runtime.AppSnapshot);
        _pageRefreshRequested = true;
        _pageRefreshRevision++;
        _ = RefreshPageDataAsync();
    }

    private async Task RefreshPageDataAsync()
    {
        if (_runtime is null || _pageRefreshInProgress || !CanRenderPanel)
        {
            return;
        }

        _pageRefreshInProgress = true;
        try
        {
            while (_pageRefreshRequested && CanRenderPanel)
            {
                _pageRefreshRequested = false;
                long revision = _pageRefreshRevision;
                AppSnapshot latest = _runtime.AppSnapshot;
                bool connected = latest.ActiveController.Endpoint.Kind == EndpointKind.Remote
                    ? latest.ActiveController.State == EndpointSessionState.Connected
                    : latest.LocalDevice.CoreState == CoreState.Running;
                if (!connected)
                {
                    break;
                }

                try
                {
                    await _runtime.RefreshPanelDataAsync();
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception exception)
                {
                    if (revision == _pageRefreshRevision && CanRenderPanel)
                    {
                        ShowError(exception.Message);
                    }
                }
            }
        }
        finally
        {
            _pageRefreshInProgress = false;
        }
    }


    private void TrafficGraph_SizeChanged(object sender, SizeChangedEventArgs e) => DrawTraffic();

    private void DrawTraffic()
    {
        if (TrafficGraph is null || UploadLine is null || DownloadLine is null)
        {
            return;
        }

        IReadOnlyList<TrafficSample> samples = _trafficHistory.Samples;
        double width = Math.Max(1, TrafficGraph.ActualWidth);
        double peak = samples.Count == 0
            ? 1
            : Math.Max(1, samples.Max(sample => Math.Max(sample.UploadBytesPerSecond, sample.DownloadBytesPerSecond)));
        PointCollection upload = new PointCollection();
        PointCollection download = new PointCollection();
        for (int i = 0; i < TrafficSampleBuffer.Capacity; i++)
        {
            int index = i - (TrafficSampleBuffer.Capacity - samples.Count);
            TrafficSample sample = index < 0 ? default : samples[index];
            double x = i * width / (TrafficSampleBuffer.Capacity - 1);
            double height = Math.Max(3, TrafficGraph.ActualHeight) - 2;
            upload.Add(new Windows.Foundation.Point(x, height - (height - 2) * Math.Max(0, sample.UploadBytesPerSecond) / peak));
            download.Add(new Windows.Foundation.Point(x, height - (height - 2) * Math.Max(0, sample.DownloadBytesPerSecond) / peak));
        }
        UploadLine.Points = upload;
        DownloadLine.Points = download;
    }

    private void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && !_isPinned)
        {
            HidePanel();
            e.Handled = true;
        }
    }

    private void ApplyStatusTone(PanelStatusTone tone)
    {
        StatusNeutral.Visibility = tone == PanelStatusTone.Neutral ? Visibility.Visible : Visibility.Collapsed;
        StatusRunning.Visibility = tone == PanelStatusTone.Running ? Visibility.Visible : Visibility.Collapsed;
        StatusPending.Visibility = tone == PanelStatusTone.Pending ? Visibility.Visible : Visibility.Collapsed;
        StatusFailed.Visibility = tone == PanelStatusTone.Failed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatCoreState(CoreState state) =>
        LocalizationService.Get(PanelDisplayFormatting.CoreStateKey(state));

    private static string FormatEndpointState(EndpointSessionState state) =>
        LocalizationService.Get(PanelDisplayFormatting.EndpointStateKey(state));

    private static string FormatDisplayedError(ErrorCode errorCode, string? detail)
    {
        string? key = PanelDisplayFormatting.ErrorKey(errorCode);
        string? sanitizedDetail = ErrorSanitizer.SanitizeNullable(detail);
        if (key is null) { return sanitizedDetail ?? string.Empty; }
        string localized = LocalizationService.Get(key);
        return string.IsNullOrEmpty(sanitizedDetail)
            ? localized
            : LocalizationService.Format("ControllerErrorWithDetailFormat", localized, sanitizedDetail);
    }

    private static string FormatRate(double bytesPerSecond) => PanelDisplayFormatting.FormatRate(bytesPerSecond);
    private static string FormatBytes(long bytes) => PanelDisplayFormatting.FormatBytes(bytes);
}
