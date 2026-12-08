using System.Net;
using System.Security.Cryptography.X509Certificates;
using ClashTray.App;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class SettingsEndpointEditorTests
{
    private static EndpointDescriptor Remote => EndpointUriNormalizer.CreateRemoteDescriptor(
        new("office"), "Office", new Uri("https://office.example.test"));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SettingsOnlyEditsTheDetailsAndPreservesTheLastCommittedAvailability(bool enabled)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointStore disk = new(paths);
        await runtime.SaveRemoteEndpointAsync(new(Remote with { IsEnabled = !enabled }));
        SettingsEndpointEditor editor = new(runtime, new()) { EditingEndpoint = Remote };
        EndpointDraftSubmission draft = EndpointDraftMapper.CreateSubmission(Remote.Id, "Renamed", Remote.BaseUri,
            EndpointTransportChoice.HttpsSystemTrust, false, "synthetic", null, true, DateTimeOffset.UtcNow);
        Task<PageCommandResult> save;
        using (OperationGate.Lease lease = await EndpointStore.Transactions.AcquireAsync())
        {
            save = editor.SaveAsync(draft);
            EndpointStoreLoadResult current = await disk.ReadForEditAsync(CancellationToken.None);
            await disk.UpsertUnderLeaseAsync(new(Remote with { IsEnabled = enabled }), current, current.Pending, CancellationToken.None);
        }
        Assert.IsTrue((await save).Succeeded);
        EndpointRecord saved = (await disk.LoadAsync()).Endpoints.Single();
        Assert.AreEqual(enabled, saved.Descriptor.IsEnabled);
        Assert.AreEqual("Renamed", saved.Descriptor.DisplayName);
        Assert.AreEqual("synthetic", await new EndpointSecretStore(paths).GetAsync(saved.SecretReference!));
        Assert.AreEqual(saved.Descriptor, runtime.Endpoints[1]);
    }

    [TestMethod]
    [DataRow(EndpointTransportSecurity.HttpsSystemTrust, false)]
    [DataRow(EndpointTransportSecurity.HttpsSystemTrust, true)]
    [DataRow(EndpointTransportSecurity.HttpsCustomCertificate, false)]
    [DataRow(EndpointTransportSecurity.HttpsCustomCertificate, true)]
    [DataRow(EndpointTransportSecurity.HttpExplicitlyConfirmed, false)]
    [DataRow(EndpointTransportSecurity.HttpExplicitlyConfirmed, true)]
    public async Task SavingCredentialsAndAdmittingTrafficRespectIndependentEnabledStates(EndpointTransportSecurity security, bool initiallyEnabled)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointStore disk = new(paths);
        bool http = security == EndpointTransportSecurity.HttpExplicitlyConfirmed;
        EndpointDescriptor endpoint = Remote with { IsEnabled = initiallyEnabled, Security = security,
            BaseUri = http ? new("http://office.example.test/") : Remote.BaseUri };
        using X509Certificate2 ca = TestCertificateAuthority.Create("CN=Saved CA");
        ReadOnlyMemory<byte>? certificate = null;
        if (security == EndpointTransportSecurity.HttpsCustomCertificate) { certificate = ca.Export(X509ContentType.Cert); }
        DateTimeOffset? acknowledgment = http ? DateTimeOffset.UtcNow : null;
        await runtime.ProvisionRemoteEndpointAsync(endpoint, "original", certificate, acknowledgment);
        foreach (bool enabled in new[] { initiallyEnabled, !initiallyEnabled, initiallyEnabled })
        {
            endpoint = endpoint with { IsEnabled = enabled };
            await runtime.UpdateRemoteEndpointAsync(endpoint.Id, endpoint, "updated", null, acknowledgment);
            EndpointRecord current = (await disk.LoadAsync()).Endpoints.Single();
            Assert.AreEqual(endpoint, current.Descriptor);
            Assert.AreEqual("updated", await new EndpointSecretStore(paths).GetAsync(current.SecretReference!));
            Assert.AreEqual(certificate.HasValue, current.CertificateReference is not null);
            if (!enabled)
            {
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.SelectEndpointAsync(endpoint.Id));
                await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => runtime.TestRemoteEndpointAsync(endpoint.Id));
            }
            Assert.AreEqual(EndpointId.Local, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        }
    }

    [TestMethod]
    [DataRow("address")]
    [DataRow("trust")]
    [DataRow("name")]
    public async Task QueuedFormCannotOverwriteAnotherEditorsConnectionDetailsOrCredentials(string change)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        await runtime.ProvisionRemoteEndpointAsync(Remote, "original", null, null);
        SettingsEndpointEditor editor = new(runtime, new()) { EditingEndpoint = Remote };
        EndpointDraftSubmission draft = EndpointDraftMapper.CreateSubmission(Remote.Id, "User edit", Remote.BaseUri,
            EndpointTransportChoice.HttpsSystemTrust, false, "intended-for-original", null, true, DateTimeOffset.UtcNow);
        using X509Certificate2 ca = TestCertificateAuthority.Create("CN=Other editor");
        EndpointDescriptor external = change switch
        {
            "address" => Remote with { BaseUri = new("https://second.example.test/") },
            "trust" => Remote with { Security = EndpointTransportSecurity.HttpsCustomCertificate },
            _ => Remote with { DisplayName = "Other edit" }
        };
        ReadOnlyMemory<byte>? material = null;
        if (change == "trust") { material = ca.Export(X509ContentType.Cert); }
        await runtime.UpdateRemoteEndpointAsync(Remote.Id, external, "other-secret", material, null);
        PageCommandResult result = await editor.SaveAsync(draft);
        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.Error));
        EndpointRecord saved = (await new EndpointStore(paths).LoadAsync()).Endpoints.Single();
        Assert.AreEqual(external, saved.Descriptor);
        Assert.AreEqual("other-secret", await new EndpointSecretStore(paths).GetAsync(saved.SecretReference!));
        Assert.AreEqual(change == "trust", saved.CertificateReference is not null);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, EndpointSessionState.AuthenticationFailed)]
    [DataRow(HttpStatusCode.Forbidden, EndpointSessionState.AuthenticationFailed)]
    [DataRow(HttpStatusCode.NotFound, EndpointSessionState.Incompatible)]
    public async Task SettingsSelectionShowsTheConfirmedHandshakeFailure(HttpStatusCode code, EndpointSessionState state)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, endpointSessionConnector: new RejectingConnector(code));
        await runtime.SaveRemoteEndpointAsync(new(Remote));
        SettingsEndpointEditor editor = new(runtime, new());
        PageCommandResult result = await editor.SelectAsync(Remote.Id);
        Assert.AreEqual(state, runtime.EndpointSessionStatus.State);
        Assert.IsTrue(result.CanPresent);
        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(runtime.EndpointSessionStatus.ErrorMessage, result.Error);
        Assert.IsTrue((await editor.SelectAsync(EndpointId.Local)).Succeeded);
        Assert.IsFalse(result.CanPresent);
        Assert.IsFalse((await editor.SelectAsync(Remote.Id)).Succeeded);
        Assert.IsFalse(result.CanPresent, "A later attempt at the same address cannot revive older feedback.");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ARejectedProbeCannotChangeTheVisiblePendingProbe(bool sameEndpoint)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        WaitingConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, endpointSessionConnector: connector);
        await runtime.SaveRemoteEndpointAsync(new(Remote));
        EndpointDescriptor other = Remote with { Id = new("other") };
        await runtime.SaveRemoteEndpointAsync(new(other));
        SettingsEndpointEditor editor = new(runtime, new());
        Task<EndpointTestFeedback> first = editor.TestAsync(Remote.Id);
        try
        {
            await connector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            EndpointTestFeedback ignored = await editor.TestAsync(sameEndpoint ? Remote.Id : other.Id);
            Assert.IsFalse(ignored.Command.Admitted);
            Assert.AreEqual(Remote.Id, editor.TestingId);
        }
        finally { connector.Release.TrySetResult(); }
        Assert.IsFalse((await first).Command.Succeeded);
        Assert.IsNull(editor.TestingId);
    }

    private sealed class WaitingConnector : IEndpointSessionConnector
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<EndpointSession> ConnectAsync(EndpointDescriptor endpoint, long generation, long selectionRevision,
            CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            throw new HttpRequestException("Probe refused.", null, HttpStatusCode.Forbidden);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplacedSettingsSelectionCannotPublishFeedbackForAnotherAttempt(bool selectSameId)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        WaitingConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths, endpointSessionConnector: connector);
        await runtime.SaveRemoteEndpointAsync(new(Remote));
        SettingsEndpointEditor editor = new(runtime, new());
        Task<PageCommandResult> original = editor.SelectAsync(Remote.Id);
        try
        {
            await connector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<(long SelectionRevision, EndpointSession? Session)> replacement =
                runtime.SelectEndpointWithRevisionAsync(selectSameId ? Remote.Id : EndpointId.Local);
            connector.Release.TrySetResult();
            (long revision, _) = await replacement.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(runtime.EndpointSessionStatus.SelectionRevision, revision);
            PageCommandResult obsolete = await original.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(obsolete.Succeeded);
            Assert.IsFalse(obsolete.CanPresent);
        }
        finally { connector.Release.TrySetResult(); }
    }

    private sealed class RejectingConnector(HttpStatusCode code) : IEndpointSessionConnector
    {
        public Task<EndpointSession> ConnectAsync(EndpointDescriptor endpoint, long generation, long selectionRevision,
            CancellationToken cancellationToken) => throw new HttpRequestException($"Handshake rejected ({code}).", null, code);
    }
}
