using ClashTray.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private void ProxyPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(ControllerPanelPage.Proxy);

    private void RulesPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(ControllerPanelPage.Rules);

    private void ConnectionsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(ControllerPanelPage.Connections);

    private void LogsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(ControllerPanelPage.Logs);

    private void SettingsPageButton_Click(object sender, RoutedEventArgs e) => NavigateTo(ControllerPanelPage.Settings);

    private void NavigateTo(ControllerPanelPage target)
    {
        if (_runtime is null) { return; }
        switch (target)
        {
            case ControllerPanelPage.Rules: ListPageContent.Content = _rulesPage ??= new RulesPage(_runtime); break;
            case ControllerPanelPage.Connections: ListPageContent.Content = _connectionsPage ??= new ConnectionsPage(_runtime); break;
            case ControllerPanelPage.Logs: ListPageContent.Content = _logsPage ??= new LogsPage(_runtime); break;
            case ControllerPanelPage.Settings: PageContent.Content = _settingsPage ??= new SettingsPage(_runtime); break;
            case ControllerPanelPage.Proxy: break;
            default: throw new ArgumentOutOfRangeException(nameof(target));
        }
        _activePage = target;
        bool isDashboard = target == ControllerPanelPage.Proxy;
        bool isListPage = target is ControllerPanelPage.Rules or ControllerPanelPage.Connections or ControllerPanelPage.Logs;
        DashboardScrollViewer.Visibility = isDashboard ? Visibility.Visible : Visibility.Collapsed;
        OtherPageHost.Visibility = isDashboard ? Visibility.Collapsed : Visibility.Visible;
        OtherPageScrollViewer.Visibility = isDashboard || isListPage
            ? Visibility.Collapsed
            : Visibility.Visible;
        ListPageContent.Visibility = isListPage ? Visibility.Visible : Visibility.Collapsed;

        ProxyPageButton.IsChecked = isDashboard;
        RulesPageButton.IsChecked = target == ControllerPanelPage.Rules;
        ConnectionsPageButton.IsChecked = target == ControllerPanelPage.Connections;
        LogsPageButton.IsChecked = target == ControllerPanelPage.Logs;
        SettingsPageButton.IsChecked = target == ControllerPanelPage.Settings;
        UpdatePanelRefreshContext();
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
            if (_snapshotContext is not null) { UpdateActivePage(_snapshotContext); }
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
        return PanelSnapshotContext.CanRefreshPage(_runtime.AppSnapshot) ? _runtime.RefreshPanelDataAsync() : Task.CompletedTask;
    }
}
