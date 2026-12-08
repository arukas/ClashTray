using ClashTray.Contracts;
using ClashTray.Core;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Reflection;

namespace ClashTray.App;

public sealed partial class MainWindow
{
    private static readonly string AppVersion = PanelDisplayFormatting.NormalizeInformationalVersion(
        typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0-dev");

    public void UpdateAppSnapshot(AppSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!CanRenderPanel)
        {
            UpdatePanelRefreshContext();
            return;
        }

        RenderSnapshot(PanelSnapshotContext.Create(snapshot));
    }

    private void RenderSnapshot(PanelSnapshotContext context)
    {
        _snapshotContext = context;
        RuntimeSnapshot snapshot = context.Pages;
        ApplyTheme(_runtime?.Settings.Theme ?? "system");
        CoreStatus core = snapshot.Core;
        PanelHeaderPresentation header = new(context,
            _runtime?.ActiveRuntimeBinding is { ControllerReady: true } binding ? binding.ControllerPort : null,
            context.Controller.Endpoint.Kind == EndpointKind.Local && core.State == CoreState.Running && _runtime?.DashboardAvailable == true);
        CoreActionButton.IsEnabled = header.CanManageCore;
        RuleModeButton.IsEnabled = header.CanSwitchMode;
        GlobalModeButton.IsEnabled = header.CanSwitchMode;
        DirectModeButton.IsEnabled = header.CanSwitchMode;
        string? modeTooltip = header.ModeHint is { } hint ? LocalizationService.Get(hint) : null;
        ToolTipService.SetToolTip(RuleModeButton, modeTooltip);
        ToolTipService.SetToolTip(GlobalModeButton, modeTooltip);
        ToolTipService.SetToolTip(DirectModeButton, modeTooltip);
        RuleModeButton.IsChecked = header.SelectedMode == ProxyMode.Rule;
        GlobalModeButton.IsChecked = header.SelectedMode == ProxyMode.Global;
        DirectModeButton.IsChecked = header.SelectedMode == ProxyMode.Direct;
        CoreStateText.Text = LocalizationService.Get(header.StateKey);
        CoreActionButtonIcon.Glyph = header.IsRunning ? "\uF305" : "\uE768";
        string actionHint = LocalizationService.Get(header.CoreActionHint);
        ToolTipService.SetToolTip(CoreActionButton, actionHint);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CoreActionButton, actionHint);
        ApplyStatusTone(header.Tone);
        CoreVersionText.Text = string.IsNullOrWhiteSpace(core.Version)
            ? LocalizationService.Format("CoreVersionIdleFormat", AppVersion)
            : LocalizationService.Format("CoreVersionRunningFormat", core.Version, AppVersion);
        ControllerEndpointButton.Content = !header.IsLocal
            ? LocalizationService.Format("ControllerRemoteFormat", context.Controller.Endpoint.DisplayName)
            : header.DashboardPort is int port ? $"127.0.0.1:{port}/ui/" : LocalizationService.Get("ControllerCoreNotRunning");
        ControllerEndpointButton.IsEnabled = header.DashboardPort.HasValue;
        ToolTipService.SetToolTip(ControllerEndpointButton, LocalizationService.Get(header.DashboardHint));
        if (header.IsLocal)
        {
            ControllerFreshnessText.Visibility = Visibility.Collapsed;
            ControllerFreshnessText.Text = string.Empty;
        }
        else
        {
            ControllerFreshnessText.Visibility = Visibility.Visible;
            ControllerFreshnessText.Text = context.Controller.LastConfirmedAt is DateTimeOffset confirmedAt
                ? LocalizationService.Format(
                    "ControllerLastConfirmedFormat",
                    confirmedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                : LocalizationService.Get("ControllerNoConfirmedData");
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            ControllerEndpointButton, LocalizationService.Get(header.DashboardAccessibleName));
        ConnectionCountText.Text = core.ConnectionCount.ToString(CultureInfo.InvariantCulture);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(
            TrafficGraph,
            core.TrafficAvailable
                ? LocalizationService.Format(
                    "TrafficGraphSummaryFormat",
                    FormatRate(core.UploadBytesPerSecond),
                    FormatRate(core.DownloadBytesPerSecond))
                : LocalizationService.Get("TrafficUnavailable"));
        MemoryText.Text = core.MemoryAvailable ? FormatBytes(core.MemoryBytes) : LocalizationService.Get("MemoryUnavailable");
        ConfigurationText.Text = core.ConfigurationName ?? snapshot.Configurations.FirstOrDefault(c => c.IsActive)?.Name ?? LocalizationService.Get("ConfigImportPrompt");
        ErrorBanner.Message = FormatDisplayedError(
            header.IsLocal ? ErrorCode.None : context.Controller.ErrorCode,
            snapshot.ErrorMessage ?? core.ErrorMessage);
        ErrorBanner.IsOpen = !string.IsNullOrEmpty(ErrorBanner.Message);
        DownloadText.Text = FormatRate(core.DownloadBytesPerSecond);
        UploadText.Text = FormatRate(core.UploadBytesPerSecond);
        TotalTrafficText.Text = core.TrafficAvailable
            ? LocalizationService.Format("TotalTrafficFormat", FormatBytes(core.UploadBytes), FormatBytes(core.DownloadBytes))
            : LocalizationService.Get("TotalTrafficUnavailable");
        if (_trafficHistory.Observe(context.ControllerIdentity, core))
        {
            DrawTraffic();
        }

        AppSettings? settings = _runtime?.Settings;
        if (settings is not null)
        {
            HttpEndpointButton.Content = $"HTTP {settings.HttpPort}";
            HttpEndpointButton.Tag = $"127.0.0.1:{settings.HttpPort}";
            MixedEndpointButton.Content = $"Mixed {settings.MixedPort}";
            MixedEndpointButton.Tag = $"127.0.0.1:{settings.MixedPort}";
        }

        string? activeConfigurationId = snapshot.Configurations
            .FirstOrDefault(configuration => configuration.IsActive)
            ?.Id;
        bool configurationItemsChanged = ConfigurationsComboBox.Items.Count != snapshot.Configurations.Count;
        if (!configurationItemsChanged)
        {
            for (int index = 0; index < snapshot.Configurations.Count; index++)
            {
                ConfigurationProfile configuration = snapshot.Configurations[index];
                if (ConfigurationsComboBox.Items[index] is not ComboBoxItem item
                    || !string.Equals(item.Tag as string, configuration.Id, StringComparison.Ordinal)
                    || !string.Equals(item.Content as string, configuration.Name, StringComparison.Ordinal))
                {
                    configurationItemsChanged = true;
                    break;
                }
            }
        }

        if (configurationItemsChanged)
        {
            ConfigurationsComboBox.SelectionChanged -= ConfigurationsComboBox_SelectionChanged;
            ConfigurationsComboBox.Items.Clear();
            foreach (ConfigurationProfile configuration in snapshot.Configurations)
            {
                ConfigurationsComboBox.Items.Add(new ComboBoxItem
                {
                    Content = configuration.Name,
                    Tag = configuration.Id
                });
            }

            ConfigurationsComboBox.SelectionChanged += ConfigurationsComboBox_SelectionChanged;
        }

        if (!_configurationSelectionInProgress)
        {
            _selectedConfigurationId = activeConfigurationId
                ?? snapshot.Configurations.FirstOrDefault(configuration =>
                    string.Equals(configuration.Id, _selectedConfigurationId, StringComparison.OrdinalIgnoreCase))?.Id;
            ComboBoxItem? selectedItem = ConfigurationsComboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, _selectedConfigurationId, StringComparison.OrdinalIgnoreCase));
            if (!ReferenceEquals(ConfigurationsComboBox.SelectedItem, selectedItem))
            {
                ConfigurationsComboBox.SelectionChanged -= ConfigurationsComboBox_SelectionChanged;
                ConfigurationsComboBox.SelectedItem = selectedItem;
                ConfigurationsComboBox.SelectionChanged += ConfigurationsComboBox_SelectionChanged;
            }
        }

        UpdateSubscriptionSchedule(snapshot);
        UpdateActivePage(context);
    }

    private void UpdateSubscriptionSchedule(RuntimeSnapshot snapshot)
    {
        SubscriptionScheduleInfo? schedule = snapshot.SubscriptionSchedules?
            .FirstOrDefault(item => string.Equals(
                item.ProfileId,
                _selectedConfigurationId,
                StringComparison.OrdinalIgnoreCase));
        if (schedule is null)
        {
            SubscriptionSchedulePanel.Visibility = Visibility.Collapsed;
            SubscriptionScheduleText.Text = string.Empty;
            SubscriptionFailureText.Text = string.Empty;
            return;
        }

        string lastSuccess = schedule.LastSuccessAt is DateTimeOffset success
            ? success.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : LocalizationService.Get("SubscriptionNeverRefreshed");
        string nextRefresh = schedule.NextRefreshAt is DateTimeOffset next
            ? next.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : LocalizationService.Get("SubscriptionRefreshDueNow");
        SubscriptionSchedulePanel.Visibility = Visibility.Visible;
        SubscriptionScheduleText.Text = LocalizationService.Format(
            "SubscriptionScheduleFormat",
            lastSuccess,
            nextRefresh);
        if (!string.IsNullOrWhiteSpace(schedule.LastFailureReason))
        {
            string failureTime = schedule.LastFailureAt is DateTimeOffset failed
                ? failed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : LocalizationService.Get("SubscriptionFailureTimeUnknown");
            SubscriptionFailureText.Text = LocalizationService.Format(
                "SubscriptionFailureFormat",
                failureTime,
                schedule.LastFailureReason);
            SubscriptionFailureText.Visibility = Visibility.Visible;
        }
        else
        {
            SubscriptionFailureText.Text = string.Empty;
            SubscriptionFailureText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateActivePage(PanelSnapshotContext context)
    {
        switch (_activePage)
        {
            case ControllerPanelPage.Proxy: _proxyPage?.UpdateSnapshot(context); break;
            case ControllerPanelPage.Rules: _rulesPage?.UpdateSnapshot(context); break;
            case ControllerPanelPage.Connections: _connectionsPage?.UpdateSnapshot(context); break;
            case ControllerPanelPage.Logs: _logsPage?.UpdateSnapshot(context); break;
            case ControllerPanelPage.Settings: _settingsPage?.UpdateSnapshot(context); break;
        }
    }

    private void TrafficGraph_SizeChanged(object sender, SizeChangedEventArgs e) => DrawTraffic();

    private void DrawTraffic()
    {
        if (TrafficGraph is null || UploadLine is null || DownloadLine is null)
        {
            return;
        }

        IReadOnlyList<TrafficSample> samples = _trafficHistory.Samples;
        double width = Math.Max(1, TrafficGraph.ActualWidth);
        double peak = samples.Count == 0
            ? 1
            : Math.Max(1, samples.Max(sample => Math.Max(sample.UploadBytesPerSecond, sample.DownloadBytesPerSecond)));
        PointCollection upload = new PointCollection();
        PointCollection download = new PointCollection();
        for (int i = 0; i < TrafficSampleBuffer.Capacity; i++)
        {
            int index = i - (TrafficSampleBuffer.Capacity - samples.Count);
            TrafficSample sample = index < 0 ? default : samples[index];
            double x = i * width / (TrafficSampleBuffer.Capacity - 1);
            double height = Math.Max(3, TrafficGraph.ActualHeight) - 2;
            upload.Add(new Windows.Foundation.Point(x, height - (height - 2) * Math.Max(0, sample.UploadBytesPerSecond) / peak));
            download.Add(new Windows.Foundation.Point(x, height - (height - 2) * Math.Max(0, sample.DownloadBytesPerSecond) / peak));
        }
        UploadLine.Points = upload;
        DownloadLine.Points = download;
    }

    private void ApplyStatusTone(PanelStatusTone tone)
    {
        StatusNeutral.Visibility = tone == PanelStatusTone.Neutral ? Visibility.Visible : Visibility.Collapsed;
        StatusRunning.Visibility = tone == PanelStatusTone.Running ? Visibility.Visible : Visibility.Collapsed;
        StatusPending.Visibility = tone == PanelStatusTone.Pending ? Visibility.Visible : Visibility.Collapsed;
        StatusFailed.Visibility = tone == PanelStatusTone.Failed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatDisplayedError(ErrorCode errorCode, string? detail)
    {
        string? key = PanelDisplayFormatting.ErrorKey(errorCode);
        string? sanitizedDetail = ErrorSanitizer.SanitizeNullable(detail);
        if (key is null) { return sanitizedDetail ?? string.Empty; }
        string localized = LocalizationService.Get(key);
        return string.IsNullOrEmpty(sanitizedDetail)
            ? localized
            : LocalizationService.Format("ControllerErrorWithDetailFormat", localized, sanitizedDetail);
    }

    private static string FormatRate(double bytesPerSecond) => PanelDisplayFormatting.FormatRate(bytesPerSecond);
    private static string FormatBytes(long bytes) => PanelDisplayFormatting.FormatBytes(bytes);
}
