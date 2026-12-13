using ClashTray.Core;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace ClashTray.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WinUI owns this Window lifetime. AllowClose explicitly disposes the reusable page controls before the window is closed; transient page Unloaded only cancels pending searches.")]
public sealed partial class MainWindow : Window
{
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
    private AppWindow? _appWindow;
    private bool _updatingThemeControls;
    private readonly PanelPageRefresh _pageRefresh;
    private ControllerPanelPage _activePage = ControllerPanelPage.Proxy;
    private PanelSnapshotContext? _snapshotContext;
    private TrafficSampleBuffer _trafficHistory = new();

    public MainWindow(App app)
    {
        _app = app;
        _pageRefresh = new PanelPageRefresh(ReadActivePageAsync, () => CanRenderPanel, ShowError);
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
        ProxyPageContent.Content = _proxyPage;
        ApplyTheme(runtime.Settings.Theme);
        NavigateTo(ControllerPanelPage.Proxy);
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
        _pageRefresh.CancelPending();
        UpdatePanelRefreshContext();
    }

    public void AllowClose()
    {
        _allowClose = true;
        _pageRefresh.CancelPending();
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

    private void RootGrid_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && !_isPinned)
        {
            HidePanel();
            e.Handled = true;
        }
    }
}
