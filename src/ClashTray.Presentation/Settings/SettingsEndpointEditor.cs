using System.Diagnostics.CodeAnalysis;
using ClashTray.Contracts;
using ClashTray.Core;

namespace ClashTray.App;

internal sealed record EndpointRemovalFeedback(PageCommandResult Command, EndpointRemovalResult? Removal);
internal sealed record EndpointTestFeedback(PageCommandResult Command, EndpointHandshakeResult? Handshake);

[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Instantiated by the WinUI settings page in the App assembly.")]
internal sealed class SettingsEndpointEditor(ClashTrayRuntime runtime, PageCommandRunner commands)
{
    public EndpointDescriptor? EditingEndpoint { get; set; }
    public EndpointId? EditingId => EditingEndpoint?.Id;
    private string? _testingId;
    public EndpointId? TestingId => Volatile.Read(ref _testingId) is string value ? new EndpointId(value) : null;

    public Task<PageCommandResult> SaveAsync(EndpointDraftSubmission submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        EndpointDescriptor? original = EditingEndpoint;
        return commands.RunAsync(() => original is not null
            ? runtime.UpdateRemoteEndpointDetailsAsync(original, submission.Descriptor, submission.Secret,
                submission.CustomCaCertificate, submission.InsecureHttpAcknowledgedAtUtc)
            : runtime.ProvisionRemoteEndpointAsync(submission.Descriptor, submission.Secret,
                submission.CustomCaCertificate, submission.InsecureHttpAcknowledgedAtUtc));
    }

    public async Task<PageCommandResult> SelectAsync(EndpointId id)
    {
        long revision = 0;
        EndpointSession? selected = null;
        PageCommandResult result = await commands.RunAsync(async () =>
        {
            (revision, selected) = await runtime.SelectEndpointWithRevisionAsync(id).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!result.Succeeded) { return result; }
        EndpointSessionStatusEventArgs status = runtime.EndpointSessionStatus;
        bool IsCurrent()
        {
            EndpointSessionStatusEventArgs current = runtime.EndpointSessionStatus;
            return current.Endpoint.Id == id && current.SelectionRevision == revision;
        }
        return result with
        {
            Succeeded = IsCurrent() && (id == EndpointId.Local || selected is not null),
            Error = id != EndpointId.Local && selected is null ? status.ErrorMessage : null,
            IsCurrent = IsCurrent
        };
    }

    public async Task<EndpointRemovalFeedback> RemoveAsync(EndpointId id)
    {
        EndpointRemovalResult? removal = null;
        PageCommandResult command = await commands.RunAsync(async () =>
            removal = await runtime.RemoveRemoteEndpointAsync(id).ConfigureAwait(false)).ConfigureAwait(false);
        return new(command, removal);
    }

    public async Task<EndpointTestFeedback> TestAsync(EndpointId id)
    {
        EndpointHandshakeResult? handshake = null;
        PageCommandResult command = await commands.RunAsync(async () =>
        {
            Volatile.Write(ref _testingId, id.Value);
            try { handshake = await runtime.TestRemoteEndpointAsync(id).ConfigureAwait(false); }
            finally { Volatile.Write(ref _testingId, null); }
        }).ConfigureAwait(false);
        return new(command, handshake);
    }
}
