using ClashTray.Core;
using Microsoft.UI.Xaml;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private bool _coreUpdateCheckStarted;
    private CoreUpdateCheckResult? _availableCoreUpdate;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "Cancelled during AllowClose; the background check may still hold the token while it unwinds.")]
    private readonly CancellationTokenSource _coreUpdateCheckCancellation = new();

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

        NavigateTo(ControllerPanelPage.Settings);
        _settingsPage?.ApplyCoreUpdateResult(_availableCoreUpdate);
        CoreUpdateBanner.IsOpen = false;
    }
}
