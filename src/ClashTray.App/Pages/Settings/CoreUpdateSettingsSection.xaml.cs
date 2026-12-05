using ClashTray.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class CoreUpdateSettingsSection : UserControl
{
    private SettingsPageCommands _commands = null!;
    internal event Action<string?>? StatusChanged;
    private string? Status { set => StatusChanged?.Invoke(value); }

    public CoreUpdateSettingsSection() => InitializeComponent();

    internal void Initialize(SettingsPageCommands commands)
    {
        _commands = commands;
    }

    internal event Action? BusyChanged;
    internal void RefreshActions()
    {
        bool busy = _commands.Maintenance.IsBusy;
        InstallCoreButton.IsEnabled = !busy;
        CheckCoreUpdateButton.IsEnabled = !busy;
    }

    internal void ApplyCoreUpdateResult(CoreUpdateCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        CoreUpdateExpander.IsExpanded = true;
        if (!result.UpdateAvailable)
        {
            ShowStatus(
                InfoBarSeverity.Success,
                LocalizationService.Format("CoreUpdateLatestFormat", result.LatestVersion),
                null);
            return;
        }

        CoreVersionBox.Text = result.LatestVersion;
        CoreDownloadUriBox.Text = result.DownloadUri.OriginalString;
        CoreSha256Box.Text = result.Sha256 ?? string.Empty;
        string installedVersion = result.InstalledVersion ?? LocalizationService.Get("CoreUpdateUnknownVersion");
        string message = result.InstalledVersion is null
            ? LocalizationService.Format("CoreUpdateNoCoreFormat", result.LatestVersion)
            : LocalizationService.Format(
                "CoreUpdateAvailableMessageFormat",
                installedVersion,
                result.LatestVersion);
        if (string.IsNullOrEmpty(result.Sha256))
        {
            message = $"{message} {LocalizationService.Get("CoreUpdateMissingChecksum")}";
            ShowStatus(
                InfoBarSeverity.Warning,
                LocalizationService.Format("CoreUpdateAvailableTitleFormat", result.LatestVersion),
                message);
            return;
        }

        ShowStatus(
            InfoBarSeverity.Informational,
            LocalizationService.Format("CoreUpdateAvailableTitleFormat", result.LatestVersion),
            message);
    }

    private async void CheckCoreUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_commands.Maintenance.IsBusy)
        {
            return;
        }

        CoreUpdateExpander.IsExpanded = true;
        ShowStatus(
            InfoBarSeverity.Informational,
            LocalizationService.Get("CoreUpdateChecking"),
            null);
        BusyChanged?.Invoke();

        (PageCommandResult result, CoreUpdateCheckResult? check) = await _commands.CheckCoreUpdateAsync();
        BusyChanged?.Invoke();
        if (!result.Admitted)
        {
            return;
        }

        if (!result.Succeeded || check is null)
        {
            if (result.CanPresent)
            {
                ShowStatus(
                    InfoBarSeverity.Error,
                    LocalizationService.Get("CoreUpdateCheckFailed"),
                    result.Error);
            }

            return;
        }

        if (result.CanPresent)
        {
            ApplyCoreUpdateResult(check);
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string? message)
    {
        CoreUpdateCheckInfoBar.Severity = severity;
        CoreUpdateCheckInfoBar.Title = title;
        CoreUpdateCheckInfoBar.Message = message ?? string.Empty;
        CoreUpdateCheckInfoBar.IsOpen = true;
    }

    private async void InstallCoreButton_Click(object sender, RoutedEventArgs e)
    {
        string sha256 = CoreSha256Box.Text.Trim();
        if (!Uri.TryCreate(CoreDownloadUriBox.Text.Trim(), UriKind.Absolute, out Uri? uri)
            || uri is null
            || !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(CoreVersionBox.Text)
            || (sha256.Length > 0 && (sha256.Length != 64 || sha256.Any(character => !Uri.IsHexDigit(character)))))
        {
            Status = LocalizationService.Get("CoreUpdateFieldsRequired");
            return;
        }

        CoreUpdateManifest manifest = new(CoreVersionBox.Text.Trim(), uri, sha256);
        Task<PageCommandResult> pending = _commands.InstallCoreAsync(manifest);
        BusyChanged?.Invoke();
        PageCommandResult result = await pending;
        BusyChanged?.Invoke();
        if (result.CanPresent)
        {
            Status = result.Succeeded ? LocalizationService.Get("CoreUpdateDone") : result.Error;
            if (result.Succeeded)
            {
                CoreUpdateCheckInfoBar.IsOpen = false;
            }
        }
    }

    private void UseOfficialCoreUriButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CoreVersionBox.Text))
        {
            CoreVersionBox.Text = CoreUpdatePresets.PinnedVersion;
        }

        string version = CoreVersionBox.Text.Trim();
        Uri officialUri;
        try
        {
            officialUri = CoreUpdatePresets.BuildOfficialDownloadUri(version);
        }
        catch (ArgumentException)
        {
            Status = LocalizationService.Get("CoreUpdateFieldsRequired");
            return;
        }

        CoreDownloadUriBox.Text = officialUri.OriginalString;
        if (string.IsNullOrWhiteSpace(CoreSha256Box.Text)
            && version.Equals(CoreUpdatePresets.PinnedVersion, StringComparison.Ordinal))
        {
            CoreSha256Box.Text = CoreUpdatePresets.PinnedSha256;
        }
    }

}
