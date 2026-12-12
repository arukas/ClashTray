using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using ClashTray.Core;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private PanelSnapshotContext CreateLocalSmokeContext(RuntimeSnapshot snapshot) =>
        PanelSnapshotContext.Create(RuntimeSnapshotAdapter.ToAppSnapshot(snapshot, _runtime!.Settings));

    private PanelSnapshotContext CreateReadOnlySmokeContext(RuntimeSnapshot snapshot, string endpointId, long generation)
    {
        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(snapshot, _runtime!.Settings);
        EndpointDescriptor remote = new(new(endpointId), EndpointKind.Remote, endpointId,
            new Uri("https://smoke.invalid/"), EndpointTransportSecurity.HttpsSystemTrust);
        return PanelSnapshotContext.Create(app with
        {
            ActiveController = app.ActiveController with
            {
                Endpoint = remote, Generation = generation,
                State = EndpointSessionState.Reconnecting, Capabilities = EndpointCapability.None
            }
        });
    }

    private void UpdateSnapshot(RuntimeSnapshot snapshot) => RenderSnapshot(CreateLocalSmokeContext(snapshot));
    private static readonly JsonSerializerOptions DiagnosticJsonOptions = new() { WriteIndented = true };

    private static void VerifyErrorReportRedaction()
    {
        try
        {
            throw new HttpRequestException(HttpRequestError.SecureConnectionError,
                "https://private.invalid/path-key?token=secret Node-ZZ 192.0.2.1:443",
                new InvalidOperationException("Node-ZZ"));
        }
        catch (HttpRequestException exception)
        {
            exception.Data["address"] = "private.invalid";
            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                DesktopErrorReporter.CreateEvent(exception, DesktopOperation.Subscription).WriteTo(writer, null);
            }
            string report = System.Text.Encoding.UTF8.GetString(stream.ToArray());
            string[] privateValues = ["private.invalid", "path-key", "secret", "Node-ZZ", "192.0.2.1", "ClashTray\\\\src"];
            if (privateValues.Any(value => report.Contains(value, StringComparison.OrdinalIgnoreCase))
                || !report.Contains("SecureConnectionError", StringComparison.Ordinal)
                || !report.Contains(nameof(VerifyErrorReportRedaction), StringComparison.Ordinal))
            { throw new InvalidOperationException("The error report did not satisfy the privacy or stack frame requirements."); }
        }
    }
    private bool _capturingSyntheticSmoke;
    // Explicit developer-only smoke mode. Uses synthetic data, isolated storage,
    // no core initialization, no tray registration, and no network changes.
    internal async Task CaptureSmokeTestAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        _capturingSyntheticSmoke = true;
        VerifyErrorReportRedaction();
        if (_proxyPage is null || _rulesPage is not null || _connectionsPage is not null || _logsPage is not null || _settingsPage is not null)
        {
            throw new InvalidOperationException("Only the default page should be constructed at startup.");
        }
        if (NativeMethods.IsWindowVisible(_windowHandle))
        {
            throw new InvalidOperationException("Startup window was not hidden.");
        }

        TogglePanel();
        if (!NativeMethods.IsWindowVisible(_windowHandle))
        {
            throw new InvalidOperationException("Tray selection did not show the panel.");
        }

        HandleDeactivation();
        if (NativeMethods.IsWindowVisible(_windowHandle))
        {
            throw new InvalidOperationException("Deactivation did not hide the panel.");
        }

        TogglePanel();
        TogglePanel();
        if (NativeMethods.IsWindowVisible(_windowHandle))
        {
            throw new InvalidOperationException("Repeated tray selection did not hide the panel.");
        }

        ShowPanel();
        await VerifyMinimizedPanelRestoreAsync(directory);
        _isPinned = true; // Keep the diagnostic render stable if another app takes focus.
        await VerifyThemeUnlockAsync(directory);
        RuntimeSnapshot empty = _runtime!.Snapshot;
        RuntimeSnapshot sample = empty with
        {
            Core = empty.Core with
            {
                State = CoreState.Running,
                Version = "v1.19.30",
                ConfigurationName = "示例配置.yaml",
                ConnectionCount = 103,
                MemoryBytes = 95 * 1024 * 1024,
                UploadBytesPerSecond = 7168,
                DownloadBytesPerSecond = 156672,
                UploadBytes = 7864320,
                DownloadBytes = 222402969,
                TrafficAvailable = true,
                MemoryAvailable = true
            },
            Tun = TunState.Off,
            Configurations = [new("sample", "示例配置.yaml", "sample.yaml", null, null, true)],
            ProxyNodes = [
                new("香港 · 01", "Shadowsocks", "34", true, []),
                new("日本 · 02", "VLESS", "60", false, []),
                new("新加坡 · 03", "Trojan", "89", false, []),
                new("DIRECT", "Direct", "0", false, [])
            ],
            ProxyGroups = [
                new("节点选择", "Selector", "香港 · 01", ["香港 · 01", "日本 · 02", "新加坡 · 03"]),
                new("自动选择", "URLTest", "日本 · 02", ["香港 · 01", "日本 · 02"]),
                new("流媒体", "Selector", "新加坡 · 03", ["新加坡 · 03", "日本 · 02"]),
                new("国内服务", "Selector", "DIRECT", ["DIRECT", "香港 · 01"])
            ],
            Providers = [new("示例订阅", "Proxy", "HTTP", new DateTimeOffset(2026, 9, 8, 12, 0, 0, TimeSpan.Zero), null, 3)]
        };
        foreach (string theme in new[] { "light", "dark" })
        {
            foreach (bool populated in new[] { false, true })
            {
                UpdateSnapshot(populated ? sample : empty);
                ApplyTheme(theme);
                if (populated)
                {
                    SmokeTrafficClock trafficClock = new SmokeTrafficClock();
                    _trafficHistory = new TrafficSampleBuffer(trafficClock);
                    for (int i = 0; i < 60; i++)
                    {
                        if (!_trafficHistory.TryAdd(2000 + 1000 * Math.Sin(i / 3d), 80000 + 60000 * Math.Sin(i / 4d)))
                        {
                            throw new InvalidOperationException("Synthetic traffic sample was not accepted.");
                        }
                        trafficClock.Advance();
                    }

                    DrawTraffic();
                }
                await Task.Delay(350);
                RootGrid.UpdateLayout();
                RenderTargetBitmap renderer = new RenderTargetBitmap();
                await renderer.RenderAsync(RootGrid);
                IBuffer pixels = await renderer.GetPixelsAsync();
                StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(directory));
                StorageFile file = await folder.CreateFileAsync($"{(populated ? "nodes" : "empty")}-{theme}.png", CreationCollisionOption.ReplaceExisting);
                using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.ReadWrite);
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)renderer.PixelWidth, (uint)renderer.PixelHeight, 96, 96, pixels.ToArray());
                await encoder.FlushAsync();
            }
        }
        await VerifyTrafficHistoryLifecycleAsync(directory, sample, empty);
        await VerifyStatusIndicatorsAsync(directory, sample);
        await VerifyNodeScrollingAsync(directory, sample);
        await VerifyProxyDelayDisplayAsync(directory, sample);
        await VerifyRemoteFreshnessPresentationAsync(directory, sample);
        await VerifyRulesInteractionsAsync(directory, sample);
        await VerifySubscriptionValidationAsync(directory);
        await VerifyConfigurationDeletionDialogAsync(directory);
        await VerifySubscriptionEditAsync(directory);
        await VerifyTrayRecreationAsync(directory);
        await VerifyWindowsIconsAsync(directory, sample);
        await VerifyTrayProxyIntentAsync(directory);
        await VerifyDesktopDispatchAsync(directory, sample);
        await VerifyConnectionsAndLogsInteractionsAsync(directory, sample);
        await VerifyNetworkSwitchErrorPresentationAsync(directory);
        await VerifySsidFeatureScopeAsync(directory);
        await VerifySettingsDraftAsync(directory);
        await VerifySettingsSectionsAsync(directory, sample);
        NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.Rect actual);
        NativeMethods.Rect anchor = GetTrayRect();
        nint monitor = NativeMethods.MonitorFromRect(ref anchor, NativeMethods.MONITOR_DEFAULTTONEAREST);
        NativeMethods.MonitorInfo info = new NativeMethods.MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MonitorInfo>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            throw new InvalidOperationException("Monitor query failed.");
        }

        if (actual.Right > info.Work.Right || actual.Bottom > info.Work.Bottom || actual.Left < info.Work.Left || actual.Top < info.Work.Top)
        {
            throw new InvalidOperationException("Flyout escaped the work area.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "geometry.json"), JsonSerializer.Serialize(new
        {
            Window = new { actual.Left, actual.Top, actual.Right, actual.Bottom },
            WorkArea = new { info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom },
            RootGrid.ActualWidth,
            RootGrid.ActualHeight,
            RightGap = info.Work.Right - actual.Right,
            BottomGap = info.Work.Bottom - actual.Bottom,
            NodesTop = ProxyPageContent.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point()).Y,
            ScreenshotData = "synthetic; core and service operations disabled",
            StartupHidden = true,
            TrayToggle = "passed",
            DeactivationDismissal = "passed"
        }, DiagnosticJsonOptions));
        foreach ((UIElement, ControllerPanelPage) page in new[] { ((UIElement)_rulesPage!, ControllerPanelPage.Rules), ((UIElement)_connectionsPage!, ControllerPanelPage.Connections), ((UIElement)_logsPage!, ControllerPanelPage.Logs), ((UIElement)_settingsPage!, ControllerPanelPage.Settings) })
        {
            NavigateTo(page.Item2);
            await Task.Delay(100);
            RootGrid.UpdateLayout();
            bool listPage = page.Item2 is ControllerPanelPage.Rules or ControllerPanelPage.Connections or ControllerPanelPage.Logs;
            bool pageMounted = listPage
                ? ReferenceEquals(ListPageContent.Content, page.Item1)
                : ReferenceEquals(PageContent.Content, page.Item1);
            bool pageLayoutVisible = listPage
                ? ListPageContent.Visibility == Visibility.Visible
                    && OtherPageScrollViewer.Visibility == Visibility.Collapsed
                : OtherPageScrollViewer.Visibility == Visibility.Visible
                    && ListPageContent.Visibility == Visibility.Collapsed;
            if (!pageMounted || !pageLayoutVisible)
            {
                throw new InvalidOperationException($"Navigation failed: {page.Item2}");
            }

            await SaveDiagnosticFrameAsync(directory, $"page-{page.Item2}");
        }
        NavigateTo(ControllerPanelPage.Proxy);
    }

    private static async Task WaitForSmokeConditionAsync(Func<bool> condition, string operation)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException($"UI smoke did not observe completion of {operation}.");
            }

            await Task.Delay(20);
        }
    }

    private async Task SaveDiagnosticFrameAsync(string directory, string name, UIElement? element = null)
    {
        await Task.Delay(200);
        RootGrid.UpdateLayout();
        RenderTargetBitmap renderer = new RenderTargetBitmap();
        await renderer.RenderAsync(element ?? RootGrid);
        IBuffer pixels = await renderer.GetPixelsAsync();
        StorageFolder folder = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(directory));
        StorageFile file = await folder.CreateFileAsync($"{name}.png", CreationCollisionOption.ReplaceExisting);
        using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)renderer.PixelWidth, (uint)renderer.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (T descendant in VisualDescendants<T>(child))
            {
                yield return descendant;
            }
        }
    }
}
