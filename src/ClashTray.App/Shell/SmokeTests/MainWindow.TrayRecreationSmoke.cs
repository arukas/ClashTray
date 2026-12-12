using System.Text.Json;
using ClashTray.Core;
using Microsoft.UI.Xaml.Controls;
using ClashTray.Contracts;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async Task VerifyTrayProxyIntentAsync(string directory)
    {
        ClashTrayRuntime runtime = _runtime!;
        int cases = 0;
        SystemProxyState[] menuStates = [SystemProxyState.On, SystemProxyState.RestoreRequired];
        bool[] preferences = [false, true];
        foreach (SystemProxyState menuState in menuStates)
        {
            foreach (bool preference in preferences)
            {
                await runtime.SetSystemProxyAsync(preference);
                if (runtime.Snapshot.SystemProxy != SystemProxyState.Off || runtime.Settings.SystemProxyEnabled != preference)
                {
                    throw new InvalidOperationException("The isolated stopped core did not establish the requested proxy fixture.");
                }
                RuntimeSnapshot whenOpened = runtime.Snapshot with { SystemProxy = menuState };
                string label = menuState == SystemProxyState.On ? "MenuDisableSystemProxy" : "MenuRestoreSystemProxy";
                TrayMenuItem selected = TrayMenu.Create(whenOpened).Single(item => item.ResourceKey == label);
                await _app.ExecuteTrayCommandAsync(selected.Command);
                if (runtime.Settings.SystemProxyEnabled || runtime.Snapshot.SystemProxy != SystemProxyState.Off)
                {
                    throw new InvalidOperationException($"Selecting {label} with the proxy already off enabled the proxy preference.");
                }
                cases++;
            }
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "tray-proxy-intent-checks.json"),
            JsonSerializer.Serialize(new { Cases = cases, HostProxyTouched = false }, DiagnosticJsonOptions));
    }

    private async Task VerifyDesktopDispatchAsync(string directory, RuntimeSnapshot sample)
    {
        AppSnapshot fixture = RuntimeSnapshotAdapter.ToAppSnapshot(sample, _runtime!.Settings);
        EndpointDescriptor[] endpoints = [fixture.ActiveController.Endpoint,
            EndpointUriNormalizer.CreateRemoteDescriptor(new("office"), "Office", new Uri("https://office.example.test")),
            EndpointUriNormalizer.CreateRemoteDescriptor(new("home"), "Home", new Uri("https://home.example.test"))];
        List<string> displayed = [];
        int[] lengths = [1, 2, 3, 8, 32];
        int sequence = 0;
        foreach (int length in lengths)
        {
            AppSnapshot expected = fixture;
            for (int i = 0; i < length; i++)
            {
                sequence++;
                EndpointDescriptor endpoint = endpoints[sequence % endpoints.Length];
                expected = fixture with
                {
                    Endpoints = endpoints,
                    LocalDevice = fixture.LocalDevice with { CoreState = (sequence & 1) == 0 ? CoreState.Failed : CoreState.Stopped },
                    ActiveController = fixture.ActiveController with
                    {
                        Endpoint = endpoint, Generation = sequence, Status = sample.Core with { Version = $"dispatch-{sequence}" },
                        Capabilities = endpoint.Kind == EndpointKind.Local ? EndpointCapabilityDefaults.Local : EndpointCapabilityDefaults.Remote
                    }
                };
                _app.OnAppSnapshotChanged(_runtime, expected);
            }
            TaskCompletionSource applied = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(() =>
                {
                    EndpointDescriptor endpoint = expected.ActiveController.Endpoint;
                    bool local = endpoint.Kind == EndpointKind.Local;
                    if (_snapshotContext?.Controller.Endpoint == endpoint && _snapshotContext.Controller.Generation == expected.ActiveController.Generation
                        && _trayIcon?.State == TrayStateProjection.FromDevice(expected.LocalDevice)
                        && CoreActionButton.IsEnabled == local
                        && (local || Equals(ControllerEndpointButton.Content, LocalizationService.Format("ControllerRemoteFormat", endpoint.DisplayName)))
                        && CoreVersionText.Text.Contains($"dispatch-{sequence}", StringComparison.Ordinal))
                    {
                        displayed.Add(endpoint.Id.Value);
                        applied.SetResult();
                    }
                    else
                    {
                        applied.SetException(new InvalidOperationException($"The tray and panel did not apply the last of {length} queued snapshots."));
                    }
                }))
            {
                throw new InvalidOperationException("The smoke dispatcher rejected the verification callback.");
            }
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "desktop-dispatch-checks.json"),
            JsonSerializer.Serialize(new { Bursts = lengths.Length, Revisions = sequence, DisplayedEndpoints = displayed }, DiagnosticJsonOptions));

        TrayCommand[] modes = [TrayCommand.Rule, TrayCommand.Global, TrayCommand.Direct];
        foreach (TrayCommand mode in modes)
        {
            ErrorBanner.IsOpen = false;
            ErrorBanner.Message = "";
            await _app.ExecuteTrayCommandAsync(mode);
            if (!ErrorBanner.IsOpen || ErrorBanner.Severity != InfoBarSeverity.Error || string.IsNullOrWhiteSpace(ErrorBanner.Message))
            {
                throw new InvalidOperationException($"The stopped local controller did not surface a command error for {mode}.");
            }
        }
        ErrorBanner.IsOpen = false;
        _app.OnAppSnapshotChanged(_runtime, _runtime.AppSnapshot);
        await File.WriteAllTextAsync(Path.Combine(directory, "desktop-error-checks.json"),
            JsonSerializer.Serialize(new { LocalModeFailuresShown = modes.Length }, DiagnosticJsonOptions));
    }

    private async Task VerifyTrayRecreationAsync(string directory)
    {
        int registrations = 0;
        int modifications = 0;
        bool failUpdate = false;
        string? tooltip = null;
        bool Notify(uint message, ref NativeMethods.NotifyIconData data)
        {
            if (message == NativeMethods.NIM_MODIFY)
            {
                modifications++;
                if (failUpdate) { return false; }
            }
            if (message == NativeMethods.NIM_ADD) { registrations++; }
            if (message is NativeMethods.NIM_MODIFY or NativeMethods.NIM_ADD) { tooltip = data.Tip; }
            return true;
        }

        const int WindowProcedure = -4;
        nint previous = NativeMethods.GetWindowLongPtr(_windowHandle, WindowProcedure);
        nint style = NativeMethods.GetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE);
        uint message = NativeMethods.RegisterWindowMessage("TaskbarCreated");
        try
        {
            using TrayIconService tray = new(this, _ => { }, () => { }, Notify);
            tray.Install();
            for (int i = 0; i < 100; i++) { tray.SetState(TrayState.Stopped); }
            void CheckUpdates(int expected)
            {
                if (modifications != expected) { throw new InvalidOperationException($"Expected {expected} tray updates, observed {modifications}."); }
            }
            CheckUpdates(0);
            failUpdate = true;
            tray.SetState(TrayState.Running);
            failUpdate = false;
            tray.SetState(TrayState.Running);
            tray.SetState(TrayState.Running);
            CheckUpdates(2);
            if (tooltip != LocalizationService.Get("TrayTooltipRunning"))
            { throw new InvalidOperationException("The failed tray update was not retried."); }
            tray.SetTheme("Light");
            tray.SetTheme("Light");
            CheckUpdates(3);
            tray.ShowInfo("Test", "Notification");
            CheckUpdates(4);
            nint subclass = NativeMethods.GetWindowLongPtr(_windowHandle, WindowProcedure);
            if (subclass == previous || message == 0) { throw new InvalidOperationException("Tray window procedure was not installed."); }
            foreach (TrayState state in Enum.GetValues<TrayState>())
            {
                tray.SetState(state);
                string? expectedTip = tooltip;
                int expectedCount = registrations + 1;
                if (!NativeMethods.PostMessage(_windowHandle, message, 0, 0)) { throw new InvalidOperationException("Could not enqueue TaskbarCreated."); }
                await WaitForSmokeConditionAsync(() => registrations == expectedCount, "notification icon recreation");
                if (tray.State != state || tooltip != expectedTip || NativeMethods.GetWindowLongPtr(_windowHandle, WindowProcedure) != subclass)
                {
                    throw new InvalidOperationException($"TaskbarCreated lost tray state, tooltip or window procedure for {state}.");
                }
            }
        }
        finally { NativeMethods.SetWindowLongPtr(_windowHandle, NativeMethods.GWL_EXSTYLE, style); }
        if (NativeMethods.GetWindowLongPtr(_windowHandle, WindowProcedure) != previous)
        {
            throw new InvalidOperationException("Disposing the tray did not restore the original window procedure.");
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "tray-recreation-checks.json"),
            JsonSerializer.Serialize(new { Registrations = registrations, RestoredWindowProcedure = true }, DiagnosticJsonOptions));
    }
}
