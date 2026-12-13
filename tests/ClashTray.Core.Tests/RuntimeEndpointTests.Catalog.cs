using System.Security.Cryptography.X509Certificates;
using System.Text;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

public sealed partial class RuntimeEndpointTests
{
    [TestMethod]
    public async Task RuntimeExposesLocalAndSavedRemoteEndpointSummaries()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        EndpointCatalogLoadResult saved = await runtime.SaveRemoteEndpointAsync(new EndpointRecord(
            remote,
            SecretReference: "office-secret"));

        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, saved.RemoteStoreStatus);
        Assert.AreEqual(2, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
        Assert.AreEqual(new EndpointId("office"), runtime.Endpoints[1].Id);
        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, runtime.EndpointStoreStatus);
    }

    [TestMethod]
    public async Task RuntimeTestsRemoteEndpointWithoutChangingActiveTarget()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        StaticConnector connector = new();
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(
            paths,
            null,
            null,
            null,
            null,
            null,
            null,
            connector,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointHandshakeResult result = await runtime.TestRemoteEndpointAsync(remote.Id);

        Assert.AreEqual(EndpointSessionState.Connected, result.State);
        Assert.AreEqual(EndpointId.Local, runtime.EndpointSessionStatus.Endpoint.Id);
        Assert.AreEqual(EndpointSessionState.Disconnected, runtime.EndpointSessionStatus.State);
        Assert.AreEqual(1, connector.CallCount);
    }

    [TestMethod]
    public async Task RuntimeKeepsLocalEndpointWhenRemoteMetadataIsCorrupt()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.EndpointStoreFile, "{not-json");
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);

        EndpointCatalogLoadResult loaded = await runtime.LoadEndpointCatalogAsync();

        Assert.AreEqual(EndpointStoreLoadStatus.Recovered, loaded.RemoteStoreStatus);
        Assert.AreEqual(1, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
        Assert.IsFalse(string.IsNullOrWhiteSpace(runtime.EndpointStoreMessage));
    }

    [TestMethod]
    public async Task RuntimeRemovesRemoteEndpointWithoutTouchingLocalTarget()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointRemovalResult result = await runtime.RemoveRemoteEndpointAsync(remote.Id);

        Assert.IsTrue(result.Removed);
        Assert.AreEqual(1, runtime.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, runtime.Endpoints[0].Id);
    }

    [TestMethod]
    public async Task RuntimeUpdatesRemoteEndpointWithoutChangingItsIdentity()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        EndpointCatalogLoadResult updated = await runtime.UpdateRemoteEndpointAsync(
            remote.Id,
            remote with
            {
                DisplayName = "Office renamed",
                BaseUri = new Uri("https://new-office.example.test")
            },
            secret: null,
            customCaCertificate: null,
            insecureHttpAcknowledgedAtUtc: null);

        Assert.AreEqual(EndpointStoreLoadStatus.Loaded, updated.RemoteStoreStatus);
        Assert.AreEqual(2, runtime.Endpoints.Count);
        Assert.AreEqual(new EndpointId("office"), runtime.Endpoints[1].Id);
        Assert.AreEqual("Office renamed", runtime.Endpoints[1].DisplayName);
        Assert.AreEqual("https://new-office.example.test/", runtime.Endpoints[1].BaseUri.AbsoluteUri);
    }

    [TestMethod]
    public async Task RuntimePublishesUnifiedAppSnapshotWhenEndpointCatalogChanges()
    {
        await using TestFixtureDirectory fixtureDirectory = new();
        string root = fixtureDirectory.Root;
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        await using ClashTrayRuntime runtime = RuntimeTestBuilder.Create(paths);
        TaskCompletionSource<AppSnapshot> changed = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<RuntimeSnapshot> legacyChanged = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.AppSnapshotChanged += (_, snapshot) => changed.TrySetResult(snapshot);
        runtime.SnapshotChanged += (_, snapshot) => legacyChanged.TrySetResult(snapshot);
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        await runtime.SaveRemoteEndpointAsync(new EndpointRecord(remote));

        AppSnapshot published = await changed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        RuntimeSnapshot publishedLegacy = await legacyChanged.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.AreEqual(2, published.Endpoints.Count);
        Assert.AreEqual(EndpointId.Local, published.ActiveController.Endpoint.Id);
        Assert.AreEqual(EndpointId.Local, published.Endpoints[0].Id);
        Assert.AreEqual(new EndpointId("office"), published.Endpoints[1].Id);
        Assert.AreEqual(EndpointCapabilityDefaults.Local, published.ActiveController.Capabilities);
        Assert.AreEqual(runtime.Snapshot.Core.State, publishedLegacy.Core.State);
    }

    [TestMethod]
    [DataRow("office", CatalogAction.RenameOffice)]
    [DataRow("office", CatalogAction.RenameSecond)]
    [DataRow("office", CatalogAction.RemoveOffice)]
    [DataRow("office", CatalogAction.Reload)]
    [DataRow("second", CatalogAction.RenameOffice)]
    [DataRow("second", CatalogAction.RenameSecond)]
    [DataRow("second", CatalogAction.RemoveOffice)]
    [DataRow("second", CatalogAction.Reload)]
    public async Task CatalogCommandPairsKeepPublishedSelectionAndStoredEndpointsInAgreement(string initial, CatalogAction first)
    {
        await using TestFixtureDirectory fixture = new();
        foreach (CatalogAction second in Enum.GetValues<CatalogAction>())
        {
            string root = Path.Combine(fixture.Root, $"{first}-{second}");
            await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(root, new StaticConnector());
            EndpointStore disk = new(new AppPaths(Path.Combine(root, "local"), Path.Combine(root, "service")));
            await runtime.SelectEndpointAsync(new(initial));
            EndpointId expectedActive = new(initial);
            Dictionary<EndpointId, EndpointDescriptor> expected = runtime.Endpoints.ToDictionary(item => item.Id);
            EndpointDescriptor office = expected[new("office")];
            EndpointDescriptor other = expected[new("second")];
            foreach (CatalogAction action in new[] { first, second })
            {
                EndpointDescriptor edited = action == CatalogAction.RenameSecond ? other : office;
                if (action != CatalogAction.Reload)
                {
                    if (action == CatalogAction.RemoveOffice) { expected.Remove(office.Id); }
                    else { expected[edited.Id] = edited with { DisplayName = edited.DisplayName + " updated" }; }
                    if (expectedActive == edited.Id) { expectedActive = EndpointId.Local; }
                }
                TaskCompletionSource<AppSnapshot> page = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<RuntimeSnapshot> tray = new(TaskCreationOptions.RunContinuationsAsynchronously);
                EndpointDescriptor[] expectedEntries = expected.Values.ToArray();
                EndpointDescriptor active = expected[expectedActive];
                void OnPage(object? sender, AppSnapshot snapshot)
                {
                    if (snapshot.ActiveController.Endpoint == active && snapshot.Endpoints.Count == expectedEntries.Length
                        && expectedEntries.All(snapshot.Endpoints.Contains))
                    {
                        page.TrySetResult(snapshot);
                    }
                }
                void OnTray(object? sender, RuntimeSnapshot snapshot) => tray.TrySetResult(snapshot);
                runtime.AppSnapshotChanged += OnPage;
                runtime.SnapshotChanged += OnTray;
                try
                {
                    if (action == CatalogAction.Reload) { await runtime.LoadEndpointCatalogAsync(); }
                    else if (action == CatalogAction.RemoveOffice) { await runtime.RemoveRemoteEndpointAsync(office.Id); }
                    else { await runtime.SaveRemoteEndpointAsync(new EndpointRecord(expected[edited.Id])); }
                    AppSnapshot published = await page.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    RuntimeSnapshot local = await tray.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.AreEqual(local.Core.State, published.LocalDevice.CoreState);
                    Assert.AreEqual(expected[expectedActive], published.ActiveController.Endpoint);
                    EndpointStoreLoadResult stored = await disk.LoadAsync();
                    CollectionAssert.AreEquivalent(expected.Values.Where(item => item.Kind == EndpointKind.Remote).ToArray(),
                        stored.Endpoints.Select(item => item.Descriptor).ToArray(), $"{initial}, {first}, {second}");
                }
                finally
                {
                    runtime.AppSnapshotChanged -= OnPage;
                    runtime.SnapshotChanged -= OnTray;
                }
            }
        }
    }

    [TestMethod]
    [DataRow("secret", false)]
    [DataRow("secret", true)]
    [DataRow("ca", false)]
    [DataRow("ca", true)]
    [DataRow("disable", false)]
    [DataRow("disable", true)]
    [DataRow("remove", true)]
    [DataRow("unrelated", false)]
    [DataRow("unrelated", true)]
    [DataRow("unchanged", true)]
    public async Task CatalogCommitsDuringTheFirstReadKeepOnlyTheMatchingConnection(string change, bool reloadFromDisk)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore disk = new(paths);
        TaskCompletionSource reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        StaticConnector connector = new()
        {
            BeforeResponse = async (_, token) =>
            {
                reading.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, connector);
        EndpointDescriptor office = runtime.Endpoints.Single(endpoint => endpoint.Id.Value == "office")
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        EndpointRecord active = new(office, "one-secret", "one-ca");
        await runtime.SaveRemoteEndpointAsync(active);
        Task<EndpointSession?> selection = runtime.SelectEndpointAsync(office.Id);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            EndpointRecord next = change switch
            {
                "secret" => active with { SecretReference = "two-secret" },
                "ca" => active with { CertificateReference = "two-ca" },
                "disable" => active with { Descriptor = office with { IsEnabled = false } },
                "unrelated" => new(runtime.Endpoints.Single(endpoint => endpoint.Id.Value == "second") with { DisplayName = "Renamed" }),
                _ => active
            };
            if (reloadFromDisk)
            {
                if (change == "remove") { await disk.DeleteAsync(office.Id); }
                else { await disk.UpsertAsync(next); }
                await runtime.LoadEndpointCatalogAsync();
            }
            else { await runtime.SaveRemoteEndpointAsync(next); }
        }
        finally { release.TrySetResult(); }

        bool retained = change is "unrelated" or "unchanged";
        EndpointSession? selected = await selection.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(retained, selected is not null, "First read returned a transport for obsolete catalog inputs.");
        AppSnapshot page = runtime.AppSnapshot;
        Assert.AreEqual(retained ? office.Id : EndpointId.Local, page.ActiveController.Endpoint.Id);
        Assert.IsTrue(page.Endpoints.Contains(page.ActiveController.Endpoint));
        if (retained) { await runtime.SetModeAsync(ProxyMode.Direct); }
        Assert.AreEqual(retained ? 1 : 0, connector.ModePatchCount);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task InterruptedCredentialCleanupReloadsTheCommittedCatalogAndRetriesOnlyUnownedReferences(bool blockCa, bool adopted)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore disk = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        EndpointDescriptor target = EndpointUriNormalizer.CreateRemoteDescriptor(new("retiring"), "Retiring", new Uri("https://retiring.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using System.Security.Cryptography.X509Certificates.X509Certificate2 ca = TestCertificateAuthority.Create("CN=Retiring test CA");
        byte[] bytes = ca.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert);
        await using (ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector()))
        {
            await runtime.ProvisionRemoteEndpointAsync(target, "synthetic", bytes, null);
            await runtime.SelectEndpointAsync(target.Id);
            string lockedFile = blockCa ? paths.EndpointCertificatesFile : paths.EndpointSecretsFile;
            using FileStream locked = new(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { await runtime.RemoveRemoteEndpointAsync(target.Id); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            Assert.IsFalse((await disk.LoadAsync()).Endpoints.Any(row => row.Descriptor.Id == target.Id));
            Assert.IsFalse(runtime.AppSnapshot.Endpoints.Any(endpoint => endpoint.Id == target.Id));
            Assert.AreEqual(EndpointId.Local, runtime.AppSnapshot.ActiveController.Endpoint.Id);
        }

        if (adopted)
        {
            EndpointDescriptor successor = target with { Id = new("successor") };
            if (blockCa) { await disk.UpsertAsync(new(successor, CertificateReference: "RETIRING-CA")); }
            else { await disk.UpsertAsync(new(successor with { Security = EndpointTransportSecurity.HttpsSystemTrust }, "RETIRING-SECRET")); }
        }
        await using ClashTrayRuntime restarted = new(paths);
        await restarted.LoadEndpointCatalogAsync();
        await restarted.LoadEndpointCatalogAsync();
        Assert.AreEqual(adopted && !blockCa ? "synthetic" : null, await secrets.GetAsync("retiring-secret"));
        byte[]? remainingCa = await certificates.GetAsync("retiring-ca");
        if (adopted && blockCa) { CollectionAssert.AreEqual(bytes, remainingCa); }
        else { Assert.IsNull(remainingCa); }
    }

    [TestMethod]
    [DataRow("office", "second")]
    [DataRow("second", "office")]
    public async Task ReadersKeepAnImmutableCatalogAcrossSelectionRenameAndRemoval(string first, string second)
    {
        await using TestFixtureDirectory fixture = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector());
        await runtime.SelectEndpointAsync(new(first));
        AppSnapshot original = runtime.AppSnapshot;
        EndpointDescriptor originalActive = original.ActiveController.Endpoint;
        EndpointDescriptor[] expected = original.Endpoints.ToArray();
        using CancellationTokenSource stop = new();
        TaskCompletionSource[] ready = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        Task[] readers = ready.Select(signal => Task.Run(async () =>
        {
            do
            {
                AppSnapshot snapshot = runtime.AppSnapshot;
                Assert.AreEqual(1, snapshot.Endpoints.Count(endpoint => endpoint == snapshot.ActiveController.Endpoint && endpoint.IsEnabled));
                signal.TrySetResult();
                await Task.Delay(1);
            } while (!stop.IsCancellationRequested);
        })).ToArray();
        try
        {
            await Task.WhenAll(ready.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < 4; i++)
            {
                await runtime.SelectEndpointAsync(new(second));
                await runtime.RemoveRemoteEndpointAsync(originalActive.Id);
                await runtime.SaveRemoteEndpointAsync(new(originalActive with { DisplayName = $"Renamed {i}" }));
                await runtime.SelectEndpointAsync(originalActive.Id);
                await runtime.LoadEndpointCatalogAsync();
            }
        }
        finally { await stop.CancelAsync(); await Task.WhenAll(readers); }
        CollectionAssert.AreEqual(expected, original.Endpoints.ToArray());
        Assert.AreEqual(originalActive, original.ActiveController.Endpoint);
        if (original.Endpoints is IList<EndpointDescriptor> mutable)
        {
            Assert.ThrowsExactly<NotSupportedException>(() => mutable[0] = originalActive);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReimportingTheSameCaInEitherEncodingKeepsTheConfirmedSession(bool beginWithPem)
    {
        await using TestFixtureDirectory fixture = new();
        await using ClashTrayRuntime runtime = await CreateSelectionFixtureAsync(fixture.Root, new StaticConnector());
        EndpointDescriptor remote = EndpointUriNormalizer.CreateRemoteDescriptor(new("ca-format"), "CA", new Uri("https://ca.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using X509Certificate2 ca = TestCertificateAuthority.Create("CN=Same CA");
        byte[] pem = Encoding.UTF8.GetBytes(ca.ExportCertificatePem());
        byte[] der = ca.Export(X509ContentType.Cert);
        await runtime.ProvisionRemoteEndpointAsync(remote, null, beginWithPem ? pem : der, null);
        await runtime.SelectEndpointAsync(remote.Id);
        EndpointStore disk = new(new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service")));
        async Task<string?> ReferenceAsync() => (await disk.LoadAsync()).Endpoints.Single(row => row.Descriptor.Id == remote.Id).CertificateReference;
        string? reference = await ReferenceAsync();
        long generation = runtime.AppSnapshot.ActiveController.Generation;
        foreach (byte[] encoding in new[] { der, pem, der })
        {
            await runtime.UpdateRemoteEndpointAsync(remote.Id, remote, null, encoding, null);
            Assert.AreEqual(reference, await ReferenceAsync());
            Assert.AreEqual(remote.Id, runtime.AppSnapshot.ActiveController.Endpoint.Id);
            Assert.AreEqual(generation, runtime.AppSnapshot.ActiveController.Generation);
        }
    }

    public enum CatalogAction { RenameOffice, RemoveOffice, RenameSecond, Reload }
}
