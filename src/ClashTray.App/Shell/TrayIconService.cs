using ClashTray.Contracts;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace ClashTray.App;

internal sealed class TrayIconService : IDisposable
{
    internal delegate bool NotifyIcon(uint message, ref NativeMethods.NotifyIconData data);
    private readonly NotifyIcon _notifyIcon;
    private const uint CallbackMessage = NativeMethods.WM_USER + 0x2A1;
    private readonly IntPtr _windowHandle;
    private readonly NativeMethods.WindowProc _windowProc;
    private readonly Action<TrayInteraction> _interactionHandler;
    private readonly Action _deactivationHandler;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _previousWindowProc;
    private NativeMethods.NotifyIconData _data;
    private bool _installed;
    private bool _updatePending;
    private bool _disposed;
    private bool _ownsIcon;
    private bool _version4;
    private string _assetTheme = "Dark";
    private static readonly Guid IconIdentity = new("06eaac46-982f-4741-b490-6f8f2fe8bb21");

    public TrayIconService(
        Microsoft.UI.Xaml.Window window,
        Action<TrayInteraction> interactionHandler,
        Action deactivationHandler,
        NotifyIcon? notifyIcon = null)
    {
        _notifyIcon = notifyIcon ?? NativeMethods.Shell_NotifyIcon;
        _windowHandle = WindowNative.GetWindowHandle(window);
        _interactionHandler = interactionHandler;
        _deactivationHandler = deactivationHandler;
        _windowProc = WindowProc;
        _taskbarCreatedMessage = NativeMethods.RegisterWindowMessage("TaskbarCreated");
    }

    public TrayState State { get; private set; } = TrayState.Stopped;

    public void Install()
    {
        if (_installed)
        {
            return;
        }

        long extendedStyle = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
        extendedStyle |= NativeMethods.WS_EX_TOOLWINDOW;
        extendedStyle &= ~NativeMethods.WS_EX_APPWINDOW;
        NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE, new IntPtr(extendedStyle));
        if (_previousWindowProc == IntPtr.Zero)
        {
            _previousWindowProc = NativeMethods.SetWindowLongPtr(
                _windowHandle,
                -4,
                Marshal.GetFunctionPointerForDelegate(_windowProc));
        }

        _data = new NativeMethods.NotifyIconData
        {
            Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconData>(),
            WindowHandle = _windowHandle,
            Id = 1,
            Flags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP | NativeMethods.NIF_GUID | NativeMethods.NIF_SHOWTIP,
            GuidItem = IconIdentity,
            CallbackMessage = CallbackMessage,
            IconHandle = LoadTrayIcon(),
            Tip = Tooltip(State),
            Info = string.Empty,
            InfoTitle = string.Empty
        };
        _installed = _notifyIcon(NativeMethods.NIM_ADD, ref _data);
        if (_installed)
        {
            _updatePending = false;
            _data.TimeoutOrVersion = NativeMethods.NOTIFYICON_VERSION_4;
            _version4 = _notifyIcon(NativeMethods.NIM_SETVERSION, ref _data);
        }
        else
        {
            _version4 = false;
            ReleaseIcon();
        }
    }

    public void SetTheme(string assetTheme)
    {
        if (assetTheme is not ("Light" or "Dark"))
        {
            throw new ArgumentOutOfRangeException(nameof(assetTheme));
        }

        UpdateIcon(State, assetTheme);
    }

    public void SetState(TrayState state) => UpdateIcon(state, _assetTheme);

    private void UpdateIcon(TrayState state, string theme)
    {
        bool changed = State != state || _assetTheme != theme;
        State = state;
        _assetTheme = theme;
        if (!_installed || (!changed && !_updatePending))
        {
            return;
        }

        if (changed)
        {
            ReleaseIcon();
            _data.IconHandle = LoadTrayIcon();
            _data.Tip = Tooltip(state);
        }

        _updatePending = !_notifyIcon(NativeMethods.NIM_MODIFY, ref _data);
    }

    private static string Tooltip(TrayState state) => state switch
    {
        TrayState.Connecting => LocalizationService.Get("TrayTooltipConnecting"),
        TrayState.Running => LocalizationService.Get("TrayTooltipRunning"),
        TrayState.SystemProxy => LocalizationService.Get("TrayTooltipSystemProxy"),
        TrayState.Tun => LocalizationService.Get("TrayTooltipTun"),
        TrayState.Paused => LocalizationService.Get("TrayTooltipPaused"),
        TrayState.Error => LocalizationService.Get("TrayTooltipError"),
        _ => LocalizationService.Get("TrayTooltipStopped")
    };

    public bool TryGetIconRect(out NativeMethods.Rect rect)
    {
        NativeMethods.NotifyIconIdentifier identifier = new NativeMethods.NotifyIconIdentifier
        {
            Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.NotifyIconIdentifier>(),
            WindowHandle = _windowHandle,
            Id = 1,
            Guid = IconIdentity
        };
        return NativeMethods.Shell_NotifyIconGetRect(ref identifier, out rect) == NativeMethods.S_OK;
    }

    public void ShowInfo(string title, string message)
    {
        if (!_installed)
        {
            return;
        }

        _data.InfoTitle = Truncate(title, 63);
        _data.Info = Truncate(message, 255);
        _data.InfoFlags = NativeMethods.NIIF_INFO | NativeMethods.NIIF_RESPECT_QUIET_TIME;
        uint flags = _data.Flags;
        _data.Flags |= NativeMethods.NIF_INFO;
        _ = _notifyIcon(NativeMethods.NIM_MODIFY, ref _data);
        _data.Flags = flags;
        _data.InfoTitle = string.Empty;
        _data.Info = string.Empty;
        _data.InfoFlags = 0;
    }

    public TrayCommand ShowContextMenu(IReadOnlyList<TrayMenuItem> items)
    {
        nint menu = NativeMethods.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return TrayCommand.Separator;
        }

        try
        {
            foreach (TrayMenuItem item in items)
            {
                if (item.Command == TrayCommand.Separator)
                {
                    NativeMethods.AppendMenu(menu, NativeMethods.MF_SEPARATOR, 0, null);
                }
                else
                {
                    NativeMethods.AppendMenu(menu, item.Enabled ? NativeMethods.MF_STRING : NativeMethods.MF_GRAYED,
                        (uint)item.Command, LocalizationService.Get(item.ResourceKey));
                }
            }

            NativeMethods.GetCursorPos(out NativeMethods.Point point);
            NativeMethods.SetForegroundWindow(_windowHandle);
            uint selected = NativeMethods.TrackPopupMenu(
                menu,
                NativeMethods.TPM_RIGHTBUTTON | NativeMethods.TPM_RETURNCMD,
                point.X,
                point.Y,
                0,
                _windowHandle,
                IntPtr.Zero);
            NativeMethods.PostMessage(_windowHandle, NativeMethods.WM_NULL, IntPtr.Zero, IntPtr.Zero);
            return (TrayCommand)selected;
        }
        finally
        {
            NativeMethods.DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_installed)
        {
            _notifyIcon(NativeMethods.NIM_DELETE, ref _data);
            _installed = false;
        }

        if (_previousWindowProc != IntPtr.Zero)
        {
            NativeMethods.SetWindowLongPtr(_windowHandle, -4, _previousWindowProc);
        }

        ReleaseIcon();
    }

    private IntPtr WindowProc(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == CallbackMessage)
        {
            TrayInteraction? interaction = TrayCallback.Decode(lParam.ToInt64(), _version4);
            if (interaction is not null)
            {
                _interactionHandler(interaction.Value);
            }
        }
        else if (message == _taskbarCreatedMessage)
        {
            ReleaseIcon();
            _installed = false;
            Install();
        }
        else if (message == NativeMethods.WM_ACTIVATE && (wParam.ToInt32() & 0xFFFF) == NativeMethods.WA_INACTIVE)
        {
            _deactivationHandler();
        }

        return _previousWindowProc == IntPtr.Zero
            ? IntPtr.Zero
            : NativeMethods.CallWindowProc(_previousWindowProc, windowHandle, message, wParam, lParam);
    }

    private static string Truncate(string value, int maximumLength) =>
        value.Length <= maximumLength ? value : value[..maximumLength];

    private IntPtr LoadTrayIcon()
    {
        nint handle = LoadTrayAsset(State, _assetTheme, NativeMethods.GetDpiForWindow(_windowHandle));
        _ownsIcon = handle != IntPtr.Zero;
        return _ownsIcon ? handle : NativeMethods.LoadIcon(IntPtr.Zero, new IntPtr(NativeMethods.IDI_APPLICATION));
    }

    internal static nint LoadTrayAsset(TrayState state, string theme, uint dpi)
    {
        string assetName = state switch
        {
            TrayState.Connecting => "Connecting",
            TrayState.Error => "Error",
            TrayState.Paused => "Paused",
            TrayState.Running or TrayState.SystemProxy or TrayState.Tun => "Connected",
            _ => "Disconnected"
        };
        string path = Path.Combine(
            AppContext.BaseDirectory,
            "Assets",
            "Themes",
            theme,
            "Tray",
            "ico",
            $"ClashTray-Tray-{assetName}.ico");
        return NativeMethods.LoadImage(
            IntPtr.Zero,
            path,
            NativeMethods.IMAGE_ICON,
            GetSmallIconMetric(NativeMethods.SM_CXSMICON, dpi),
            GetSmallIconMetric(NativeMethods.SM_CYSMICON, dpi),
            NativeMethods.LR_LOADFROMFILE);
    }

    private static int GetSmallIconMetric(int metric, uint dpi)
    {
        int value = dpi == 0
            ? NativeMethods.GetSystemMetrics(metric)
            : NativeMethods.GetSystemMetricsForDpi(metric, dpi);
        return value > 0 ? value : 16;
    }

    private void ReleaseIcon()
    {
        if (_ownsIcon && _data.IconHandle != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_data.IconHandle);
        }

        _data.IconHandle = IntPtr.Zero;
        _ownsIcon = false;
    }
}
