using System.Text.Json;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using ClashTray.Core;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task VerifyStatusIndicatorsAsync(string directory, RuntimeSnapshot sample)
    {
        (CoreState State, string Indicator)[] localCases =
        [
            (CoreState.Running, "StatusRunning"),
            (CoreState.Failed, "StatusFailed"),
            (CoreState.Starting, "StatusPending"),
            (CoreState.Stopped, "StatusNeutral")
        ];
        Dictionary<string, string> checks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((CoreState state, string expected) in localCases)
        {
            UpdateSnapshot(sample with { Core = sample.Core with { State = state } });
            string actual = CurrentStatusIndicator ?? "<none>";
            checks[$"Local{state}"] = actual;
            if (actual != expected || CoreStateText.Text != LocalizationService.Get(PanelDisplayFormatting.CoreStateKey(state)))
            {
                throw new InvalidOperationException($"Core status {state} did not show {expected}.");
            }
        }

        AppSnapshot app = RuntimeSnapshotAdapter.ToAppSnapshot(sample, _runtime!.Settings);
        UpdateAppSnapshot(app);
        if (ControllerEndpointButton.IsEnabled || !Equals(ControllerEndpointButton.Content, LocalizationService.Get("ControllerPending")))
        {
            throw new InvalidOperationException("The running core exposed an unconfirmed controller.");
        }
        int port = app.ActiveController.Endpoint.BaseUri.Port;
        UpdateAppSnapshot(app with { LocalDevice = app.LocalDevice with { ReadyController = new(port, true) } });
        if (!ControllerEndpointButton.IsEnabled || !Equals(ControllerEndpointButton.Content, $"127.0.0.1:{port}/ui/"))
        {
            throw new InvalidOperationException("Controller readiness alone did not enable the dashboard.");
        }
        UpdateAppSnapshot(app with { LocalDevice = app.LocalDevice with { ReadyController = new(port, false) } });
        if (!ControllerEndpointButton.IsEnabled || !Equals(ControllerEndpointButton.Content, $"127.0.0.1:{port}/"))
        {
            throw new InvalidOperationException("Missing assets did not switch the dashboard to copying the address.");
        }
        EndpointDescriptor remote = new EndpointDescriptor(
            new EndpointId("status-remote"),
            EndpointKind.Remote,
            "status-remote",
            new Uri("https://smoke.invalid/"),
            EndpointTransportSecurity.HttpsSystemTrust);
        UpdateAppSnapshot(app with
        {
            ActiveController = app.ActiveController with
            {
                Endpoint = remote,
                Generation = app.ActiveController.Generation + 1,
                State = EndpointSessionState.AuthenticationFailed,
                Capabilities = EndpointCapability.None
            }
        });
        string remoteState = CurrentStatusIndicator ?? "<none>";
        checks["RemoteAuthenticationFailed"] = remoteState;
        await File.WriteAllTextAsync(Path.Combine(directory, "status-indicator-checks.json"), JsonSerializer.Serialize(checks, DiagnosticJsonOptions));
        if (remoteState != "StatusFailed"
            || CoreStateText.Text != LocalizationService.Get("ControllerStateAuthenticationFailed"))
        {
            throw new InvalidOperationException("Remote authentication failure did not show StatusFailed.");
        }
    }

    private string CurrentStatusIndicator =>
        new FrameworkElement[] { StatusNeutral, StatusRunning, StatusPending, StatusFailed }
            .FirstOrDefault(indicator => indicator.Visibility == Visibility.Visible)?.Name ?? "<none>";

    private async Task VerifyTrafficHistoryLifecycleAsync(string directory, RuntimeSnapshot sample, RuntimeSnapshot empty)
    {
        UpdateSnapshot(sample);
        UpdateSnapshot(empty);
        RootGrid.UpdateLayout();
        bool unavailableCleared = _trafficHistory.Count == 0
            && IsFlat(UploadLine.Points)
            && IsFlat(DownloadLine.Points);

        UpdateSnapshot(sample);
        bool resumedImmediately = _trafficHistory.Count == 1
            && _trafficHistory.Samples[0].UploadBytesPerSecond == sample.Core.UploadBytesPerSecond;

        RuntimeSnapshot changed = sample with
        {
            Core = sample.Core with { UploadBytesPerSecond = 4096 }
        };
        AppSnapshot changedApp = RuntimeSnapshotAdapter.ToAppSnapshot(changed, _runtime!.Settings);
        UpdateAppSnapshot(changedApp with
        {
            ActiveController = changedApp.ActiveController with
            {
                Generation = changedApp.ActiveController.Generation + 1
            }
        });
        bool generationReset = _trafficHistory.Count == 1
            && _trafficHistory.Samples[0].UploadBytesPerSecond == 4096;

        await File.WriteAllTextAsync(Path.Combine(directory, "traffic-history-checks.json"), JsonSerializer.Serialize(new
        {
            UnavailableCleared = unavailableCleared,
            ResumedImmediately = resumedImmediately,
            GenerationReset = generationReset,
            SampleCount = _trafficHistory.Count,
            NetworkStateChanged = false,
            TunTouched = false
        }, DiagnosticJsonOptions));
        if (!unavailableCleared || !resumedImmediately || !generationReset)
        {
            throw new InvalidOperationException("Traffic history did not reset and resume with its controller session.");
        }
    }

    private static bool IsFlat(PointCollection points) =>
        points.Count > 0 && points.All(point => point.Y == points[0].Y);

    private async Task VerifyMinimizedPanelRestoreAsync(string directory)
    {
        PinButton_Click(PinButton, new RoutedEventArgs());
        if (!_isPinned || !NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.Rect initial))
        {
            throw new InvalidOperationException("Could not prepare the pinned-window restore regression.");
        }

        if (!NativeMethods.SetWindowPos(
            _windowHandle, IntPtr.Zero, initial.Left, initial.Top, initial.Width + 32, initial.Height,
            NativeMethods.SWP_NOACTIVATE)
            || !NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.Rect resized))
        {
            throw new InvalidOperationException("Could not resize the pinned window before minimizing it.");
        }

        foreach (Action restore in new Action[] { TogglePanel, ShowPanel })
        {
            NativeMethods.ShowWindow(_windowHandle, NativeMethods.SW_MINIMIZE);
            if (!NativeMethods.IsIconic(_windowHandle) || CanRenderPanel)
            {
                throw new InvalidOperationException("The pinned panel did not enter the minimized state.");
            }

            restore();
            if (!CanRenderPanel)
            {
                throw new InvalidOperationException($"{restore.Method.Name} did not restore the minimized pinned panel.");
            }

            if (!NativeMethods.GetWindowRect(_windowHandle, out NativeMethods.Rect restored)
                || restored.Left != resized.Left || restored.Top != resized.Top
                || restored.Width != resized.Width || restored.Height != resized.Height)
            {
                throw new InvalidOperationException($"{restore.Method.Name} changed the pinned window's restored bounds.");
            }
        }

        TogglePanel();
        if (NativeMethods.IsWindowVisible(_windowHandle))
        {
            throw new InvalidOperationException("Tray selection did not hide the restored pinned panel.");
        }

        TogglePanel();
        if (!CanRenderPanel)
        {
            throw new InvalidOperationException("Tray selection did not reopen the hidden pinned panel.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "minimized-panel-restore.json"),
            JsonSerializer.Serialize(new
            {
                TrayToggleRestores = true,
                OpenPanelRestores = true,
                MinimizedPanelCannotRender = true,
                RestoredBoundsPreserved = true,
                NormalTogglePreserved = true
            }, DiagnosticJsonOptions));
        PinButton_Click(PinButton, new RoutedEventArgs());
    }

    private async Task VerifyThemeUnlockAsync(string directory)
    {
        if (NakhimovThemeOption.Visibility != Visibility.Collapsed)
        {
            throw new InvalidOperationException("Locked theme is visible before the gesture.");
        }

        IInvokeProvider invoke = (IInvokeProvider)new ButtonAutomationPeer(LogoButton).GetPattern(PatternInterface.Invoke);
        for (int index = 0; index < 4; index++)
        {
            invoke.Invoke();
            await Task.Delay(50);
        }
        if (_runtime!.Settings.NakhimovUnlocked || _themeName == "nakhimov")
        {
            throw new InvalidOperationException("Theme unlocked before the fifth click.");
        }

        invoke.Invoke();
        for (int attempt = 0; attempt < 50; attempt++)
        {
            await Task.Delay(50);
            if (_runtime.Settings.NakhimovUnlocked && !_unlockInProgress)
            {
                break;
            }
        }
        if (!_runtime.Settings.NakhimovUnlocked || _themeName != "nakhimov"
            || NakhimovThemeOption.Visibility != Visibility.Visible
            || _logoAsset != "Nakhimov")
        {
            throw new InvalidOperationException("Fifth Logo button invocation did not enable the theme.");
        }

        SettingsStore store = new ClashTray.Core.SettingsStore(new ClashTray.Core.AppPaths(
            Path.Combine(directory, "user"), Path.Combine(directory, "service")));
        AppSettings restored = await store.LoadAsync();
        if (!restored.NakhimovUnlocked || restored.Theme != "nakhimov")
        {
            throw new InvalidOperationException("Unlock state was not persisted.");
        }

        await SaveDiagnosticFrameAsync(directory, "nakhimov-unlocked");
        EasterEggTip.IsOpen = false;
        await SaveDiagnosticFrameAsync(directory, "nakhimov-panel");
        await _runtime.UpdateSettingsAsync(new AppSettingsPatch(Theme: SettingPatchValue.Set("light")));
        ApplyTheme(_runtime.Settings.Theme);
        if (NakhimovThemeOption.Visibility != Visibility.Visible || _logoAsset != "Light")
        {
            throw new InvalidOperationException("Switching back lost unlock state or kept the wrong logo.");
        }

        if (((SolidColorBrush)((ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Default"])["ClashTrayCanvasBrush"]).Color
            != Windows.UI.Color.FromArgb(255, 25, 28, 34))
        {
            throw new InvalidOperationException("Normal dark palette was not restored.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "theme-unlock-checks.json"), JsonSerializer.Serialize(new
        {
            HiddenUntilUnlocked = true,
            FourClicksStayLocked = true,
            FifthButtonInvocationUnlocks = true,
            NakhimovLogoSelected = true,
            SavedStateReloads = true,
            SwitchBackKeepsUnlock = true,
            OriginalPaletteRestored = true,
            ManualChecks = "Physical mouse double-click timing and OS high contrast require manual verification."
        }, DiagnosticJsonOptions));
        ResetLogoClicks();
    }

    private sealed class SmokeTrafficClock : TimeProvider
    {
        private long _timestamp;

        public override long GetTimestamp() => _timestamp;

        public void Advance() => _timestamp += TimeSpan.TicksPerSecond;
    }
}
