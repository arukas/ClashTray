using ClashTray.Contracts;
using Windows.Storage.Pickers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;
using Windows.Storage;

namespace ClashTray.App;

public sealed record ConfigurationChoice(string Id, string Name);

public sealed partial class MainWindow
{
    private int _pendingSelections;
    private bool _syncingChoices;
    private string? SelectedConfigurationId => (ConfigurationsComboBox.SelectedItem as ConfigurationChoice)?.Id;

    private void UpdateConfigurationChoices(RuntimeSnapshot snapshot)
    {
        string? selectedId = _pendingSelections > 0 ? SelectedConfigurationId
            : snapshot.Configurations.FirstOrDefault(profile => profile.IsActive)?.Id;
        ConfigurationChoice[] choices = snapshot.Configurations.Select(profile => new ConfigurationChoice(profile.Id, profile.Name)).ToArray();
        _syncingChoices = true;
        try
        {
            if (ConfigurationsComboBox.ItemsSource is not ConfigurationChoice[] current || !current.SequenceEqual(choices))
            {
                ConfigurationsComboBox.ItemsSource = choices;
            }
            ConfigurationsComboBox.SelectedIndex = Array.FindIndex(choices, choice =>
                string.Equals(choice.Id, selectedId, StringComparison.OrdinalIgnoreCase));
        }
        finally { _syncingChoices = false; }
        UpdateSubscriptionSchedule(snapshot);
    }

    private async Task ImportLocalConfigurationAsync()
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            FileOpenPicker picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".yaml");
            picker.FileTypeFilter.Add(".yml");
            InitializeWithWindow.Initialize(picker, _windowHandle);
            StorageFile file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            await _runtime.ImportLocalConfigurationAsync(file.Path);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private async Task ImportSubscriptionAsync()
    {
        if (_runtime is null)
        {
            return;
        }

        try
        {
            TextBox urlBox = new TextBox
            {
                PlaceholderText = LocalizationService.Get("DialogSubscriptionUrlPlaceholder"),
                MinWidth = 320
            };
            InfoBar validation = new InfoBar
            {
                Severity = InfoBarSeverity.Error,
                IsClosable = false,
                IsOpen = false,
                Margin = new Thickness(0, 4, 0, 0)
            };
            TextBox nameBox = new TextBox { PlaceholderText = LocalizationService.Get("DialogOptionalNamePlaceholder"), Margin = new Thickness(0, 8, 0, 0) };
            StackPanel content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = LocalizationService.Get("DialogSubscriptionUrlLabel") },
                    urlBox,
                    validation,
                    nameBox
                }
            };
            ContentDialog dialog = new ContentDialog
            {
                Title = LocalizationService.Get("DialogAddSubscriptionTitle"),
                Content = content,
                PrimaryButtonText = LocalizationService.Get("DialogAdd"),
                CloseButtonText = LocalizationService.Get("DialogCancel"),
                XamlRoot = RootGrid.XamlRoot
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (SubscriptionImportInput.TryParseUri(urlBox.Text, out Uri? parsed))
                {
                    dialog.Tag = parsed;
                    validation.IsOpen = false;
                    return;
                }

                validation.Message = LocalizationService.Get("DialogSubscriptionUrlInvalid");
                validation.IsOpen = true;
                args.Cancel = true;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || dialog.Tag is not Uri uri)
            {
                return;
            }

            await _runtime.ImportSubscriptionAsync(uri, string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim());
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private async void ImportLocalButton_Click(object sender, RoutedEventArgs e) => await ImportLocalConfigurationAsync();

    private async void ImportSubscriptionButton_Click(object sender, RoutedEventArgs e) => await ImportSubscriptionAsync();

    private async void RefreshConfigurationButton_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationProfile? selected = GetSelectedConfiguration();
        if (selected is not null && _runtime is not null)
        {
            try
            {
                await _runtime.ReloadConfigurationAsync(selected);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
        }
    }

    private async void DeleteConfigurationButton_Click(object sender, RoutedEventArgs e)
    {
        ConfigurationProfile? selected = GetSelectedConfiguration();
        if (selected is not null && _runtime is not null)
        {
            try
            {
                if (!await ConfirmConfigurationDeletionAsync(selected)) { return; }

                await _runtime.DeleteConfigurationAsync(selected);
            }
            catch (Exception exception)
            {
                ShowError(exception.Message);
            }
        }
    }

    private async Task<bool> ConfirmConfigurationDeletionAsync(ConfigurationProfile selected)
    {
        ContentDialog dialog = new ContentDialog
        {
            Title = LocalizationService.Get("DialogDeleteConfigTitle"),
            Content = selected.IsActive
                ? LocalizationService.Format("DialogDeleteConfigActiveFormat", selected.Name)
                : LocalizationService.Format("DialogDeleteConfigFormat", selected.Name),
            PrimaryButtonText = LocalizationService.Get("DialogDelete"),
            CloseButtonText = LocalizationService.Get("DialogCancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void ConfigurationsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingChoices || SelectedConfigurationId is not { } id || _runtime is null) { return; }
        _pendingSelections++;
        try
        {
            UpdateSubscriptionSchedule(_runtime.Snapshot);
            await _runtime.SetActiveConfigurationAsync(id);
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
        finally
        {
            if (--_pendingSelections == 0 && !_allowClose) { UpdateConfigurationChoices(_runtime.Snapshot); }
        }
    }

    private ConfigurationProfile? GetSelectedConfiguration()
    {
        string? id = SelectedConfigurationId;
        return _runtime?.Snapshot.Configurations.FirstOrDefault(configuration => configuration.Id == id);
    }
}
