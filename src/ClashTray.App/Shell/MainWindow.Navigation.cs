using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private void NavigateTo(ControllerPanelPage target)
    {
        UIElement? page = target switch
        {
            ControllerPanelPage.Proxy => _proxyPage,
            ControllerPanelPage.Rules => _rulesPage,
            ControllerPanelPage.Connections => _connectionsPage,
            ControllerPanelPage.Logs => _logsPage,
            ControllerPanelPage.Settings => _settingsPage,
            _ => null
        };
        _activePage = target;
        bool isDashboard = target == ControllerPanelPage.Proxy;
        bool isListPage = target is ControllerPanelPage.Rules or ControllerPanelPage.Connections or ControllerPanelPage.Logs;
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
        RulesPageButton.IsChecked = target == ControllerPanelPage.Rules;
        ConnectionsPageButton.IsChecked = target == ControllerPanelPage.Connections;
        LogsPageButton.IsChecked = target == ControllerPanelPage.Logs;
        SettingsPageButton.IsChecked = target == ControllerPanelPage.Settings;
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
        if (_runtime?.SetPanelRefreshContext(visible, _activePage) != true || !visible)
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
        _ = _pageRefresh.RequestAsync();
    }

    private Task ReadActivePageAsync()
    {
        if (_runtime is null)
        {
            return Task.CompletedTask;
        }
        AppSnapshot latest = _runtime.AppSnapshot;
        bool connected = latest.ActiveController.Endpoint.Kind == EndpointKind.Remote
            ? latest.ActiveController.State == EndpointSessionState.Connected
            : latest.LocalDevice.CoreState == CoreState.Running;
        return connected ? _runtime.RefreshPanelDataAsync() : Task.CompletedTask;
    }
}
