using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private async void CoreActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshotContext is { Controller.Endpoint.Kind: EndpointKind.Local } shown)
        {
            await _app.ExecuteTrayCommandAsync(shown.Pages.Core.State == CoreState.Running
                ? TrayCommand.RestartCore : TrayCommand.StartCore);
        }
    }

    private async void RuleModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Rule);

    private async void GlobalModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Global);

    private async void DirectModeButton_Click(object sender, RoutedEventArgs e) => await SetModeAsync(ProxyMode.Direct);

    private async Task SetModeAsync(ProxyMode mode)
    {
        if (_snapshotContext?.ModeSwitchTarget is not { } target)
        {
            return;
        }

        await _app.SetModeAsync(mode, target);
    }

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
        if (_runtime is null || _snapshotContext is not { ReadyController: { } ready } shown)
        {
            return;
        }

        AppSnapshot latest = _runtime.AppSnapshot;
        PanelSnapshotContext current = PanelSnapshotContext.Create(latest);
        if (current.CommandTarget != shown.CommandTarget || current.ReadyController != ready)
        {
            UpdateAppSnapshot(latest);
            return;
        }

        try
        {
            Uri controllerUri = new Uri($"http://127.0.0.1:{ready.Port}/");
            if (!ready.HasDashboard)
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
}
