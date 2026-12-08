using ClashTray.Core;
using ClashTray.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClashTray.App;

public sealed partial class EndpointSettingsSection : UserControl
{
    private ClashTrayRuntime _runtime = null!;
    internal event Action<string?>? StatusChanged;
    private string? Status { set => StatusChanged?.Invoke(value); }
    private SettingsEndpointEditor _endpointEditor = null!;
    private EndpointDescriptor[] _displayedEndpoints = [];
    private EndpointId? _activeId;
    private bool _canRetryActive;
    private EndpointId? _testingId;
    private long _selectionRevision;
    private long _draftRevision;
    private bool _updatingEndpointControls;
    public EndpointSettingsSection()
    {
        InitializeComponent();
        EndpointNameBox.TextChanging += (_, _) => _draftRevision++;
        EndpointUriBox.TextChanging += (_, _) => _draftRevision++;
        EndpointCustomCaBox.TextChanging += (_, _) => _draftRevision++;
        EndpointSecretBox.PasswordChanged += (_, _) => _draftRevision++;
        EndpointHttpRiskCheckBox.Checked += (_, _) => _draftRevision++;
        EndpointHttpRiskCheckBox.Unchecked += (_, _) => _draftRevision++;
    }

    internal void Initialize(ClashTrayRuntime runtime, SettingsPageCommands commands)
    {
        _runtime = runtime;
        _endpointEditor = new(runtime, commands.Endpoints);
    }

    private async void SaveEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(EndpointNameBox.Text)
            || string.IsNullOrWhiteSpace(EndpointUriBox.Text))
        {
            Status = LocalizationService.Get("EndpointFieldsRequired");
            return;
        }

        EndpointTransportChoice transportChoice = EndpointDraftMapper.ParseTransportChoice(
            (EndpointTransportBox.SelectedItem as ComboBoxItem)?.Tag?.ToString());
        bool explicitHttp = transportChoice == EndpointTransportChoice.HttpExplicitlyConfirmed;
        if (explicitHttp && EndpointHttpRiskCheckBox.IsChecked != true)
        {
            Status = LocalizationService.Get("EndpointHttpRiskRequired");
            return;
        }

        bool customHttps = transportChoice == EndpointTransportChoice.HttpsCustomCertificate;
        if (customHttps
            && string.IsNullOrWhiteSpace(EndpointCustomCaBox.Text)
            && _endpointEditor.EditingId is null)
        {
            Status = LocalizationService.Get("EndpointCustomCaRequired");
            return;
        }

        if (!customHttps && !string.IsNullOrWhiteSpace(EndpointCustomCaBox.Text))
        {
            Status = LocalizationService.Get("EndpointCustomCaOnly");
            return;
        }

        if (!Uri.TryCreate(EndpointUriBox.Text.Trim(), UriKind.Absolute, out Uri? endpointUri)
            || endpointUri is null)
        {
            Status = LocalizationService.Get("EndpointUriInvalid");
            return;
        }

        try
        {
            EndpointId endpointId = _endpointEditor.EditingId
                ?? new EndpointId($"remote-{Guid.NewGuid():N}");
            EndpointDraftSubmission submission = EndpointDraftMapper.CreateSubmission(
                endpointId,
                EndpointNameBox.Text.Trim(),
                endpointUri,
                transportChoice,
                httpRiskConfirmed: EndpointHttpRiskCheckBox.IsChecked == true,
                secret: EndpointSecretBox.Password,
                customCaPem: EndpointCustomCaBox.Text,
                isEditing: _endpointEditor.EditingId is not null,
                nowUtc: DateTimeOffset.UtcNow);
            long selectionRevision = _selectionRevision;
            long draftRevision = _draftRevision;
            PageCommandResult result = await _endpointEditor.SaveAsync(submission);
            if (result.CanPresent)
            {
                if (result.Succeeded)
                {
                    RefreshEndpointList();
                    if (selectionRevision == _selectionRevision)
                    {
                        if (draftRevision == _draftRevision) { ClearEndpointEditor(); }
                        else { SelectSavedDraft(endpointId); }
                    }
                }
                Status = result.Succeeded ? LocalizationService.Get("EndpointSaved") : result.Error;
            }
        }
        catch (Exception exception)
        {
            Status = ErrorSanitizer.Sanitize(exception);
        }
    }

    private async void RemoveEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (EndpointListView.SelectedItem is not EndpointSettingsRow { Endpoint: EndpointDescriptor endpoint }
            || endpoint.Kind != EndpointKind.Remote)
        {
            Status = LocalizationService.Get("EndpointSelectRemote");
            return;
        }

        EndpointRemovalFeedback feedback = await _endpointEditor.RemoveAsync(endpoint.Id);
        PageCommandResult result = feedback.Command;
        if (result.CanPresent)
        {
            if (result.Succeeded) { RefreshEndpointList(); }
            Status = !result.Succeeded ? result.Error
                : LocalizationService.Get(feedback.Removal!.Removed ? "EndpointRemoved" : "EndpointNotFound");
        }
    }
    private void EndpointListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingEndpointControls)
        {
            return;
        }

        _selectionRevision++;
        if (EndpointListView.SelectedItem is EndpointSettingsRow { Endpoint: EndpointDescriptor endpoint }
            && endpoint.Kind == EndpointKind.Remote)
        {
            _endpointEditor.EditingEndpoint = endpoint;
            EndpointNameBox.Text = endpoint.DisplayName;
            EndpointUriBox.Text = endpoint.BaseUri.AbsoluteUri.TrimEnd('/');
            EndpointTransportBox.SelectedItem = EndpointTransportBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(
                    item.Tag?.ToString(),
                    endpoint.Security switch
                    {
                        EndpointTransportSecurity.HttpExplicitlyConfirmed => "http-explicit",
                        EndpointTransportSecurity.HttpsCustomCertificate => "https-custom",
                        _ => "https-system"
                    },
                    StringComparison.Ordinal));
            EndpointSecretBox.Password = string.Empty;
            EndpointCustomCaBox.Text = string.Empty;
            EndpointHttpRiskCheckBox.IsChecked = endpoint.Security == EndpointTransportSecurity.HttpExplicitlyConfirmed;
        }
        else
        {
            ClearEndpointEditor(resetSelection: false);
        }

        UpdateEndpointRemoveButton();
    }

    private async void SelectEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EndpointDescriptor endpoint })
        {
            return;
        }

        PageCommandResult result = await _endpointEditor.SelectAsync(endpoint.Id);
        if (result.CanPresent)
        {
            if (result.Succeeded) { RefreshEndpointList(); }
            Status = result.Succeeded ? LocalizationService.Format("EndpointSelected", endpoint.DisplayName) : result.Error;
        }
    }
    private async void TestEndpointButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button
            {
                Tag: EndpointDescriptor endpoint,
            }
            || endpoint.Kind != EndpointKind.Remote
            || _endpointEditor.TestingId is not null)
        {
            return;
        }

        Task<EndpointTestFeedback> pending = _endpointEditor.TestAsync(endpoint.Id);
        if (_endpointEditor.TestingId == endpoint.Id)
        {
            RefreshEndpointList();
            Status = LocalizationService.Get("EndpointTesting");
        }
        EndpointTestFeedback feedback = await pending;
        PageCommandResult result = feedback.Command;
        if (result.CanPresent)
        {
            RefreshEndpointList();
            Status = result.Succeeded
                ? LocalizationService.Format("EndpointTestSucceeded", endpoint.DisplayName,
                    feedback.Handshake!.Version ?? LocalizationService.Get("EndpointVersionUnknown"))
                : result.Error;
        }
    }
    private void EndpointTransportBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _draftRevision++;
        if (EndpointHttpRiskCheckBox is null)
        {
            return;
        }

        EndpointTransportChoice transportChoice = EndpointDraftMapper.ParseTransportChoice(
            (EndpointTransportBox.SelectedItem as ComboBoxItem)?.Tag?.ToString());
        bool explicitHttp = transportChoice == EndpointTransportChoice.HttpExplicitlyConfirmed;
        bool customHttps = transportChoice == EndpointTransportChoice.HttpsCustomCertificate;
        EndpointHttpRiskCheckBox.IsEnabled = explicitHttp;
        EndpointCustomCaBox.IsEnabled = customHttps;
        if (!explicitHttp)
        {
            EndpointHttpRiskCheckBox.IsChecked = false;
        }

        if (!customHttps)
        {
            EndpointCustomCaBox.Text = string.Empty;
        }
    }

    internal void RefreshEndpointList()
    {
        AppSnapshot snapshot = _runtime.AppSnapshot;
        UpdateEndpointList(snapshot.Endpoints, snapshot.ActiveController.Endpoint.Id, snapshot.ActiveController.State);
    }

    internal void UpdateEndpointList(IReadOnlyList<EndpointDescriptor> endpoints, EndpointId activeEndpointId, EndpointSessionState state)
    {
        EndpointId? testingId = _endpointEditor.TestingId;
        bool canRetry = activeEndpointId != EndpointId.Local && state is EndpointSessionState.Disconnected
            or EndpointSessionState.AuthenticationFailed or EndpointSessionState.CertificateFailed
            or EndpointSessionState.Incompatible or EndpointSessionState.Failed;
        if (_activeId == activeEndpointId && _testingId == testingId && _canRetryActive == canRetry
            && SnapshotDataComparer.HasSameEndpoints(_displayedEndpoints, endpoints)) { return; }
        EndpointId? selectedId = EndpointListView.SelectedItem is EndpointSettingsRow { Endpoint: EndpointDescriptor selected }
            ? selected.Id
            : null;
        _updatingEndpointControls = true;
        try
        {
            EndpointListView.Items.Clear();
            foreach (EndpointDescriptor endpoint in endpoints)
            {
                EndpointListView.Items.Add(new EndpointSettingsRow(endpoint, activeEndpointId, testingId, canRetry));
            }

            if (selectedId is EndpointId previousId)
            {
                EndpointListView.SelectedItem = EndpointListView.Items
                    .OfType<EndpointSettingsRow>()
                    .FirstOrDefault(item => item.Endpoint.Id == previousId);
            }
        }
        finally
        {
            _updatingEndpointControls = false;
        }

        _activeId = activeEndpointId;
        _canRetryActive = canRetry;
        _testingId = testingId;
        _displayedEndpoints = endpoints.ToArray();
        if (_endpointEditor.EditingId.HasValue && EndpointListView.SelectedItem is null) { ClearEndpointEditor(); }
        UpdateEndpointRemoveButton();
    }

    private void SelectSavedDraft(EndpointId id)
    {
        EndpointSettingsRow? saved = EndpointListView.Items.OfType<EndpointSettingsRow>().FirstOrDefault(row => row.Endpoint.Id == id);
        if (saved is null) { return; }
        _updatingEndpointControls = true;
        try
        {
            EndpointListView.SelectedItem = saved;
            _endpointEditor.EditingEndpoint = saved.Endpoint;
            _selectionRevision++;
        }
        finally { _updatingEndpointControls = false; }
        UpdateEndpointRemoveButton();
    }

    private void ClearEndpointEditor(bool resetSelection = true)
    {
        _selectionRevision++;
        _endpointEditor.EditingEndpoint = null;
        _updatingEndpointControls = true;
        try
        {
            if (resetSelection) { EndpointListView.SelectedIndex = -1; }
            EndpointNameBox.Text = string.Empty;
            EndpointUriBox.Text = string.Empty;
            EndpointTransportBox.SelectedIndex = 0;
            EndpointSecretBox.Password = string.Empty;
            EndpointCustomCaBox.Text = string.Empty;
            EndpointHttpRiskCheckBox.IsChecked = false;
        }
        finally
        {
            _updatingEndpointControls = false;
        }

        RemoveEndpointButton.IsEnabled = false;
    }

    private void UpdateEndpointRemoveButton()
    {
        RemoveEndpointButton.IsEnabled = EndpointListView.SelectedItem is EndpointSettingsRow
        {
            Endpoint: EndpointDescriptor { Kind: EndpointKind.Remote }
        };
    }
}
