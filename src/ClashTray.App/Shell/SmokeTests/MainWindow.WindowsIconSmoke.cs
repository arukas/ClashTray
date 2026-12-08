using System.Runtime.InteropServices;
using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task VerifyWindowsIconsAsync(string directory, RuntimeSnapshot sample)
    {
        uint[] scales = [96, 120, 144, 192, 240];
        string[] themes = ["Light", "Dark"];
        int icons = 0;
        foreach (uint dpi in scales)
        {
            int width = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CXSMICON, dpi);
            int height = NativeMethods.GetSystemMetricsForDpi(NativeMethods.SM_CYSMICON, dpi);
            foreach (string theme in themes)
            {
                foreach (TrayState state in Enum.GetValues<TrayState>())
                {
                    nint icon = TrayIconService.LoadTrayAsset(state, theme, dpi);
                    if (icon == 0) { throw new InvalidOperationException($"Missing tray icon for {theme}, {state}, {dpi} DPI."); }
                    try
                    {
                        (int w, int h) = IconBitmap.ReadSize(icon);
                        if (w != width || h != height)
                        {
                            throw new InvalidOperationException($"{theme}/{state} at {dpi} DPI loaded {w}x{h} instead of {width}x{height}.");
                        }
                        icons++;
                    }
                    finally { NativeMethods.DestroyIcon(icon); }
                }
            }
        }

        if (ReloadConfigurationButton.Content is not FontIcon { Glyph: "\uE8F7" }
            || string.IsNullOrWhiteSpace(AutomationProperties.GetName(ReloadConfigurationButton)))
        {
            throw new InvalidOperationException("The reload configuration action lost its glyph or accessible name.");
        }
        foreach (CoreState state in Enum.GetValues<CoreState>())
        {
            UpdateSnapshot(sample with { Core = sample.Core with { State = state } });
            string hint = LocalizationService.Get(state == CoreState.Running ? "ToolTipRestartCore" : "ToolTipStartCore");
            if (CoreActionButtonIcon.Glyph != (state == CoreState.Running ? "\uF305" : "\uE768")
                || !Equals(ToolTipService.GetToolTip(CoreActionButton), hint)
                || AutomationProperties.GetName(CoreActionButton) != hint)
            {
                throw new InvalidOperationException($"The core action glyph, tooltip and accessible name disagree for {state}.");
            }
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "windows-icon-checks.json"),
            JsonSerializer.Serialize(new { LoadedIconBitmaps = icons, Dpi = scales, CoreStates = Enum.GetValues<CoreState>().Length }, DiagnosticJsonOptions));
    }

    private static class IconBitmap
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IconInfo
        {
            public int IsIcon;
            public uint HotspotX, HotspotY;
            public nint Mask, Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Bitmap
        {
            public int Type, Width, Height, Stride;
            public ushort Planes, BitsPerPixel;
            public nint Bits;
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetIconInfo(nint icon, out IconInfo info);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        private static extern int GetObjectW(nint bitmap, int size, out Bitmap info);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteObject(nint handle);

        internal static (int, int) ReadSize(nint icon)
        {
            if (!GetIconInfo(icon, out IconInfo info)) { throw new InvalidOperationException("GetIconInfo failed."); }
            try
            {
                int size = Marshal.SizeOf<Bitmap>();
                if (GetObjectW(info.Color, size, out Bitmap bitmap) != size)
                {
                    throw new InvalidOperationException("Could not read the tray icon color bitmap.");
                }
                return (bitmap.Width, bitmap.Height);
            }
            finally
            {
                if (info.Color != 0) { DeleteObject(info.Color); }
                if (info.Mask != 0) { DeleteObject(info.Mask); }
            }
        }
    }
}
