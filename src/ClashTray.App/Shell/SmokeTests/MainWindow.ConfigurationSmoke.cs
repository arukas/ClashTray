using System.Net;
using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClashTray.App;

internal sealed class SmokeSubscriptionHandler : HttpMessageHandler
{
    public static SmokeSubscriptionHandler Instance { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(request.RequestUri?.AbsolutePath == "/updated" ? "proxies: []\nrules: []\n" : "proxies: []\n")
        });
    }
}

public sealed partial class MainWindow
{
    private async Task VerifySubscriptionValidationAsync(string directory)
    {
        int configurationCount = _runtime!.Snapshot.Configurations.Count;
        Task importTask = ImportSubscriptionAsync();
        await WaitForSmokeConditionAsync(() => FindOpenDialog("DialogAddSubscriptionTitle") is not null, "subscription dialog");
        ContentDialog dialog = FindOpenDialog("DialogAddSubscriptionTitle")!;
        TextBox urlBox = VisualDescendants<TextBox>(dialog).First();
        InfoBar validation = VisualDescendants<InfoBar>(dialog).Single();
        urlBox.Text = "not-a-valid-subscription-url";
        Button addButton = VisualDescendants<Button>(dialog).Single(button =>
            Equals(button.Content, LocalizationService.Get("DialogAdd")));
        IInvokeProvider addInvoker = (IInvokeProvider)new ButtonAutomationPeer(addButton).GetPattern(PatternInterface.Invoke);
        addInvoker.Invoke();
        await WaitForSmokeConditionAsync(() => validation.IsOpen, "subscription validation error");

        bool remainedOpen = FindOpenDialog("DialogAddSubscriptionTitle") is not null && !importTask.IsCompleted;
        bool correctMessage = validation.Message == LocalizationService.Get("DialogSubscriptionUrlInvalid");
        await Task.Delay(500);
        await SaveDiagnosticFrameAsync(directory, "subscription-invalid", dialog);
        if (!remainedOpen || !correctMessage)
        {
            throw new InvalidOperationException("Invalid subscription input did not keep the dialog open with localized guidance.");
        }

        Button cancelButton = VisualDescendants<Button>(dialog).Single(button =>
            Equals(button.Content, LocalizationService.Get("DialogCancel")));
        IInvokeProvider cancelInvoker = (IInvokeProvider)new ButtonAutomationPeer(cancelButton).GetPattern(PatternInterface.Invoke);
        cancelInvoker.Invoke();
        await importTask;
        bool importNotStarted = _runtime.Snapshot.Configurations.Count == configurationCount;
        if (!importNotStarted)
        {
            throw new InvalidOperationException("Invalid subscription input started an import unexpectedly.");
        }

        await File.WriteAllTextAsync(Path.Combine(directory, "subscription-validation-checks.json"), JsonSerializer.Serialize(new
        {
            InvalidInputRemainedOpen = remainedOpen,
            LocalizedGuidanceVisible = correctMessage,
            CancelClosedDialog = importTask.IsCompletedSuccessfully,
            ImportNotStarted = importNotStarted,
            NetworkStateChanged = false,
            TunTouched = false
        }, DiagnosticJsonOptions));
    }

    private async Task VerifySubscriptionEditAsync(string directory)
    {
        static void Click(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

        RuntimeSnapshot original = _snapshotContext!.Pages;
        NavigateTo(ControllerPanelPage.Proxy);
        Uri initial = new("https://example.invalid/initial");
        Uri updated = new("https://example.invalid/updated");
        ConfigurationProfile profile = await _runtime!.ImportSubscriptionAsync(initial, "示例订阅");
        UpdateSnapshot(_runtime.Snapshot);
        Click(ConfigButton);
        await WaitForSmokeConditionAsync(() => EditSubscriptionButton.IsLoaded && EditSubscriptionButton.IsEnabled, "configuration editor button");
        await SaveDiagnosticFrameAsync(directory, "subscription-picker", (FrameworkElement)((Flyout)ConfigButton.Flyout).Content);
        Click(RefreshSubscriptionButton);
        await WaitForSmokeConditionAsync(() => RefreshSubscriptionButton.IsEnabled
            && _runtime.Snapshot.Configurations.Single().LastRefreshed > profile.LastRefreshed
            && RefreshFeedback.Text == LocalizationService.Get("SubscriptionRefreshed"), "manual subscription refresh");
        if (_runtime.Snapshot.Configurations.Single().SubscriptionUri != initial || !EditSubscriptionButton.IsEnabled)
        { throw new InvalidOperationException("Manual refresh changed the subscription or blocked editing."); }
        Click(EditSubscriptionButton);
        const string title = "DialogEditSubscriptionTitle";
        await WaitForSmokeConditionAsync(() => FindOpenDialog(title) is not null, "subscription editor");
        ContentDialog dialog = FindOpenDialog(title)!;
        StackPanel fields = (StackPanel)dialog.Content;
        TextBox name = fields.Children.OfType<TextBox>().First();
        TextBox hours = fields.Children.OfType<TextBox>().Last();
        PasswordBox address = fields.Children.OfType<PasswordBox>().Single();
        InfoBar error = fields.Children.OfType<InfoBar>().Single();
        Button save = VisualDescendants<Button>(dialog).Single(button => Equals(button.Content, LocalizationService.Get("DialogSave")));
        if (name.Text != profile.Name || hours.Text.Length != 0 || address.Password != initial.AbsoluteUri
            || address.PasswordRevealMode != PasswordRevealMode.Hidden)
        { throw new InvalidOperationException("The editor did not show the selected subscription with its address hidden."); }
        await SaveDiagnosticFrameAsync(directory, "subscription-editor", dialog);
        name.Text = "更新后的订阅";
        address.Password = "invalid";
        Click(save);
        await WaitForSmokeConditionAsync(() => error.IsOpen && error.Message == LocalizationService.Get("DialogSubscriptionUrlInvalid"), "invalid edited URL");
        address.Password = updated.AbsoluteUri;
        hours.Text = "0";
        Click(save);
        await WaitForSmokeConditionAsync(() => error.IsOpen && error.Message == LocalizationService.Get("ErrorInvalidRefreshHours"), "invalid refresh interval");
        hours.Text = "6";
        Click(save);
        await WaitForSmokeConditionAsync(() => FindOpenDialog(title) is null, "saving subscription");
        ConfigurationProfile saved = _runtime.Snapshot.Configurations.Single();
        UpdateSnapshot(_runtime.Snapshot);
        if (saved.Id != profile.Id || saved.Name != "更新后的订阅" || saved.SubscriptionUri != updated || saved.RefreshHours != 6
            || !saved.IsActive || ConfigurationsComboBox.SelectedItem is not ConfigurationChoice { Name: "更新后的订阅" }
            || _runtime.Snapshot.SubscriptionSchedules!.Single().NextRefreshAt != saved.LastRefreshed?.AddHours(6))
        { throw new InvalidOperationException("Edited subscription, selection or next refresh time did not match."); }
        await _runtime.DeleteConfigurationAsync(saved);
        UpdateSnapshot(_runtime.Snapshot);
        if (EditSubscriptionButton.IsEnabled || RefreshSubscriptionButton.IsEnabled)
        { throw new InvalidOperationException("Missing subscription remained editable or refreshable."); }
        UpdateSnapshot(original);
    }

    private ContentDialog? FindOpenDialog(string titleKey) =>
        VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot)
            .Select(popup => popup.Child as ContentDialog ?? VisualDescendants<ContentDialog>(popup.Child).FirstOrDefault())
            .FirstOrDefault(candidate => candidate is not null && Equals(candidate.Title, LocalizationService.Get(titleKey)));

    private async Task VerifyConfigurationDeletionDialogAsync(string directory)
    {
        RuntimeSnapshot original = _snapshotContext!.Pages;
        ConfigurationProfile[] profiles = Enumerable.Range(0, 512).Select(i =>
            new ConfigurationProfile($"id{i}", $"name{i}", "fixture.yaml", null, null, i == 511)).ToArray();
        RuntimeSnapshot fixture = original with { Configurations = profiles };
        UpdateSnapshot(fixture);
        object items = ConfigurationsComboBox.ItemsSource;
        UpdateSnapshot(fixture with { Core = fixture.Core with { ConnectionCount = 777 } });
        if (EditSubscriptionButton.IsEnabled) { throw new InvalidOperationException("A local configuration enabled subscription editing."); }
        if (!ReferenceEquals(items, ConfigurationsComboBox.ItemsSource) || SelectedConfigurationId != "id511" || _pendingSelections != 0)
        { throw new InvalidOperationException("A metrics update changed the configuration picker."); }
        ConfigurationProfile[] renamed = [.. profiles];
        renamed[^1] = renamed[^1] with { Name = "renamed" };
        UpdateSnapshot(fixture with { Configurations = renamed });
        if (ConfigurationsComboBox.SelectedItem is not ConfigurationChoice { Id: "id511", Name: "renamed" })
        { throw new InvalidOperationException("The renamed configuration lost its selection."); }
        UpdateSnapshot(fixture with { Configurations = profiles[..^1] });
        if (ConfigurationsComboBox.SelectedIndex != -1 || _pendingSelections != 0)
        { throw new InvalidOperationException("The deleted configuration remained selected."); }
        ConfigurationsComboBox.SelectedIndex = 0;
        UpdateSnapshot(fixture);
        ConfigurationsComboBox.SelectedIndex = 1;
        await WaitForSmokeConditionAsync(() => _pendingSelections == 0, "invalid profile selections");
        if (ConfigurationsComboBox.SelectedIndex != -1 || _runtime!.Snapshot.Configurations.Count != 0)
        { throw new InvalidOperationException("A failed selection replaced the confirmed configuration."); }
        UpdateSnapshot(original);
        int cases = 0;
        bool[] choices = [false, true];
        foreach (bool active in choices)
        {
            foreach (bool confirm in choices)
            {
                ConfigurationProfile profile = new("fixture", "delete-fixture", "fixture.yaml", null, null, active);
                Task<bool> result = ConfirmConfigurationDeletionAsync(profile);
                await WaitForSmokeConditionAsync(() => FindOpenDialog("DialogDeleteConfigTitle") is not null, "delete confirmation");
                ContentDialog dialog = FindOpenDialog("DialogDeleteConfigTitle")!;
                string text = LocalizationService.Format(active ? "DialogDeleteConfigActiveFormat" : "DialogDeleteConfigFormat", profile.Name);
                if (dialog.DefaultButton != ContentDialogButton.Close || !Equals(dialog.Content, text) || result.IsCompleted)
                {
                    throw new InvalidOperationException("The deletion prompt did not identify the profile and default to cancellation.");
                }
                string buttonText = LocalizationService.Get(confirm ? "DialogDelete" : "DialogCancel");
                Button button = VisualDescendants<Button>(dialog).Single(item => Equals(item.Content, buttonText));
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                if (await result != confirm) { throw new InvalidOperationException("Unexpected deletion consent."); }
                cases++;
            }
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "delete-confirmation-checks.json"),
            JsonSerializer.Serialize(new { Cases = cases }, DiagnosticJsonOptions));
    }
}
