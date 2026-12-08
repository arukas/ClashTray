using ClashTray.Testing;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ClashTray.Contracts;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class EndpointProvisioningRecoveryTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AddingToAFullProtectedStoreLeavesTheLastReadableFileIntact(bool certificate)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        using X509Certificate2 ca = CreateCaCertificate();
        byte[] der = ca.Export(X509ContentType.Cert);
        string secret = new('界', EndpointTransportPolicy.MaxSecretCharacters);
        // All Base64 characters are legal in a JSON string. Use the shortest encoding so the
        // rewrite cannot gain capacity from different DPAPI ciphertext or escaping.
        string base64 = certificate ? Convert.ToBase64String(der) : WindowsDataProtection.ProtectString(secret);
        string value = $"\"{base64}\"";
        string field = certificate ? "certificates" : "secrets";
        string file = certificate ? paths.EndpointCertificatesFile : paths.EndpointSecretsFile;
        System.Text.StringBuilder json = new($"{{\"schemaVersion\":1,\"{field}\":{{");
        int entries = 0;
        while (true)
        {
            string row = $"{(entries == 0 ? "" : ",")}\"reference-{entries}\":{value}";
            if (json.Length + row.Length + 2 > 512 * 1024) { break; }
            json.Append(row);
            entries++;
        }
        await File.WriteAllTextAsync(file, json.Append("}}").ToString());
        byte[] before = await File.ReadAllBytesAsync(file);
        if (certificate)
        {
            Assert.AreEqual(entries, (await certificates.LoadAsync()).Certificates.Count);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => certificates.SetAsync("new-cert", der));
            CollectionAssert.AreEqual(der, await certificates.GetAsync("reference-0"));
        }
        else
        {
            Assert.AreEqual(entries, (await secrets.LoadAsync()).Secrets.Count);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => secrets.SetAsync("new-secret", secret));
            Assert.AreEqual(secret, await secrets.GetAsync("reference-0"));
        }
        CollectionAssert.AreEqual(before, await File.ReadAllBytesAsync(file));
    }

    [TestMethod]
    [DataRow(120)]
    [DataRow(122)]
    [DataRow(126)]
    [DataRow(128)]
    public async Task ValidEndpointIdsAlwaysHaveUsableReferencesAndCannotBeProvisionedTwice(int length)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore store = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        EndpointProvisioningCoordinator provisioning = new(store, secrets, certificates);
        using X509Certificate2 ca = CreateCaCertificate("CN=Length boundary");
        byte[] der = ca.Export(X509ContentType.Cert);
        string id = new('x', length);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(new(id), "Office", new Uri("https://office.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        EndpointRecord saved = await provisioning.ProvisionAsync(descriptor, "original", der, null);
        Assert.AreEqual("original", await secrets.GetAsync(saved.SecretReference!));
        CollectionAssert.AreEqual(der, await certificates.GetAsync(saved.CertificateReference!));
        EndpointDescriptor duplicate = descriptor with { Id = new(id.ToUpperInvariant()) };
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => provisioning.ProvisionAsync(duplicate, "other", der, null));
        Assert.AreEqual(descriptor.Id, (await store.LoadAsync()).Endpoints.Single().Descriptor.Id);
        Assert.AreEqual("original", await secrets.GetAsync(saved.SecretReference!));
    }

    [TestMethod]
    [DataRow("rotate", false)]
    [DataRow("rotate", true)]
    [DataRow("clear", false)]
    [DataRow("clear", true)]
    [DataRow("provision", false)]
    [DataRow("provision", true)]
    public async Task EditingOneEndpointNeverAltersAnotherEndpointsProtectedMaterial(string action, bool blockMetadata)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore store = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        EndpointProvisioningCoordinator provisioning = new(store, secrets, certificates);
        EndpointDescriptor target = EndpointUriNormalizer.CreateRemoteDescriptor(new("office"), "Office", new Uri("https://office.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        EndpointDescriptor other = target with { Id = new("other"), DisplayName = "Other" };
        using X509Certificate2 original = CreateCaCertificate("CN=Original fixture CA");
        using X509Certificate2 replacement = CreateCaCertificate("CN=Replacement fixture CA");
        byte[] originalBytes = original.Export(X509ContentType.Cert);
        byte[] replacementBytes = replacement.Export(X509ContentType.Cert);
        await secrets.SetAsync("office-secret", "original");
        await certificates.SetAsync("office-ca", originalBytes);
        EndpointRecord sibling = new(other, "OFFICE-SECRET", "OFFICE-CA");
        EndpointRecord shared = new(target, "office-secret", "office-ca");
        await store.SaveAsync(action == "provision" ? [sibling] : [sibling, shared]);

        Task<EndpointRecord> EditAsync() => action switch
        {
            "provision" => provisioning.ProvisionAsync(target, "replacement", replacementBytes, null),
            "rotate" => provisioning.UpdateAsync(target.Id, target, "replacement", replacementBytes, null),
            _ => provisioning.UpdateAsync(target.Id, target with { Security = EndpointTransportSecurity.HttpsSystemTrust },
                string.Empty, null, null)
        };
        if (blockMetadata)
        {
            using FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(EditAsync);
        }
        else { await EditAsync(); }

        IReadOnlyList<EndpointRecord> records = (await store.LoadAsync()).Endpoints;
        EndpointRecord unchanged = records.Single(row => row.Descriptor.Id == other.Id);
        Assert.AreEqual("original", await secrets.GetAsync(unchanged.SecretReference!));
        CollectionAssert.AreEqual(originalBytes, await certificates.GetAsync(unchanged.CertificateReference!));
        EndpointRecord? edited = records.SingleOrDefault(row => row.Descriptor.Id == target.Id);
        if (blockMetadata && action == "provision") { Assert.IsNull(edited); }
        else if (!blockMetadata && action == "clear")
        {
            Assert.IsNull(edited?.SecretReference);
            Assert.IsNull(edited?.CertificateReference);
        }
        else
        {
            Assert.IsNotNull(edited);
            Assert.AreEqual(blockMetadata ? "original" : "replacement", await secrets.GetAsync(edited.SecretReference!));
            CollectionAssert.AreEqual(blockMetadata ? originalBytes : replacementBytes, await certificates.GetAsync(edited.CertificateReference!));
        }
        int expectedEntries = blockMetadata || action == "clear" ? 1 : 2;
        Assert.AreEqual(expectedEntries, (await secrets.LoadAsync()).Secrets.Count);
        Assert.AreEqual(expectedEntries, (await certificates.LoadAsync()).Certificates.Count);
    }

    [TestMethod]
    public async Task FailureToStageTheSecondCredentialPreservesTheOriginalPairAndRemovesTheFirstStagedValue()
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore store = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointCertificateStore certificates = new(paths);
        EndpointProvisioningCoordinator provisioning = new(store, secrets, certificates);
        EndpointDescriptor endpoint = EndpointUriNormalizer.CreateRemoteDescriptor(new("stage"), "Stage", new Uri("https://stage.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using X509Certificate2 before = CreateCaCertificate("CN=Before staging");
        using X509Certificate2 after = CreateCaCertificate("CN=After staging");
        byte[] original = before.Export(X509ContentType.Cert);
        EndpointRecord created = await provisioning.ProvisionAsync(endpoint, "before", original, null);
        using (FileStream blocker = new(paths.EndpointCertificatesFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => provisioning.UpdateAsync(endpoint.Id, endpoint, "after",
                after.Export(X509ContentType.Cert), null));
        }
        EndpointStoreLoadResult catalog = await store.LoadAsync();
        Assert.IsFalse(catalog.Pending.HasEntries);
        Assert.AreEqual(created.SecretReference, catalog.Endpoints.Single().SecretReference);
        Assert.AreEqual("before", (await secrets.LoadAsync()).Secrets.Single().Value);
        CollectionAssert.AreEqual(original, (await certificates.LoadAsync()).Certificates.Single().Value);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CleanupReceiptOnAReadOnlyCatalogKeepsLiveEndpointsAvailable(bool retiredStillExists)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "local"), Path.Combine(fixture.Root, "service"));
        EndpointStore store = new(paths);
        EndpointSecretStore secrets = new(paths);
        EndpointDescriptor live = EndpointUriNormalizer.CreateRemoteDescriptor(new("live"), "Live", new Uri("https://live.example.test"));
        await secrets.SetAsync("live-key", "keep");
        if (retiredStillExists) { await secrets.SetAsync("retired", "obsolete"); }
        await store.SaveAsync([new(live, "live-key")]);
        System.Text.Json.Nodes.JsonNode saved = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(paths.EndpointStoreFile))!;
        saved["pending"] = System.Text.Json.Nodes.JsonNode.Parse("""{"secrets":["LIVE-KEY","retired"],"certificates":[]}""");
        await File.WriteAllTextAsync(paths.EndpointStoreFile, saved.ToJsonString());
        await using ClashTrayRuntime runtime = new(paths);
        using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            EndpointCatalogLoadResult loaded = await runtime.LoadEndpointCatalogAsync();
            Assert.IsTrue(loaded.Endpoints.Contains(live));
            Assert.IsNotNull(loaded.Message);
            Assert.IsTrue((await store.LoadAsync()).Pending.HasEntries);
        }
        await runtime.LoadEndpointCatalogAsync();
        Assert.IsFalse((await store.LoadAsync()).Pending.HasEntries);
        Assert.AreEqual("keep", await secrets.GetAsync("live-key"));
        Assert.IsNull(await secrets.GetAsync("retired"));
    }

    [TestMethod]
    public async Task ProvisionRollbackDeletesSecretAndCertificateWhenMetadataSaveFails()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor existing = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("existing"),
            "Existing",
            new Uri("https://existing.example.test"));
        EndpointDescriptor candidate = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("office"),
                "Office",
                new Uri("https://office.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using X509Certificate2 ca = CreateCaCertificate();

        try
        {
            await coordinator.ProvisionAsync(existing, null, null, null);
            using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => coordinator.ProvisionAsync(
                    candidate,
                    "controller-secret",
                    ca.Export(X509ContentType.Cert),
                    null));
            }

            Assert.IsNull(await secretStore.GetAsync("office-secret"));
            Assert.IsNull(await certificateStore.GetAsync("office-ca"));
            EndpointStoreLoadResult loaded = await endpointStore.LoadAsync();
            Assert.AreEqual(existing.Id, loaded.Endpoints.Single().Descriptor.Id);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateRollbackRestoresPreviousSecretWhenMetadataSaveFails()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        try
        {
            await coordinator.ProvisionAsync(descriptor, "old-secret", null, null);
            using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => coordinator.UpdateAsync(
                    descriptor.Id,
                    descriptor,
                    "new-secret",
                    customCaCertificate: null,
                    insecureHttpAcknowledgedAtUtc: null));
            }

            Assert.AreEqual("old-secret", await secretStore.GetAsync("office-secret"));
            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.AreEqual("office-secret", persisted.SecretReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateRollbackRestoresPreviousCertificateWhenMetadataSaveFails()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor custom = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("office"),
                "Office",
                new Uri("https://office.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        using X509Certificate2 originalCa = CreateCaCertificate("CN=ClashTray Recovery CA A");
        using X509Certificate2 rotatedCa = CreateCaCertificate("CN=ClashTray Recovery CA B");
        byte[] originalBytes = originalCa.Export(X509ContentType.Cert);

        try
        {
            await coordinator.ProvisionAsync(custom, null, originalBytes, null);
            using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => coordinator.UpdateAsync(
                    custom.Id,
                    custom,
                    secret: null,
                    customCaCertificate: rotatedCa.Export(X509ContentType.Cert),
                    insecureHttpAcknowledgedAtUtc: null));
            }

            CollectionAssert.AreEqual(originalBytes, await certificateStore.GetAsync("office-ca"));
            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.AreEqual("office-ca", persisted.CertificateReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateRollbackDeletesNewlyAddedSecretWhenMetadataSaveFails()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        try
        {
            await coordinator.ProvisionAsync(descriptor, null, null, null);
            using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => coordinator.UpdateAsync(
                    descriptor.Id,
                    descriptor,
                    "new-secret",
                    customCaCertificate: null,
                    insecureHttpAcknowledgedAtUtc: null));
            }

            Assert.IsNull(await secretStore.GetAsync("office-secret"));
            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.IsNull(persisted.SecretReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateRollbackDeletesNewlyAddedCertificateWhenMetadataSaveFails()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));
        using X509Certificate2 ca = CreateCaCertificate();

        try
        {
            await coordinator.ProvisionAsync(descriptor, null, null, null);
            using (FileStream blocker = new(paths.EndpointStoreFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => coordinator.UpdateAsync(
                    descriptor.Id,
                    descriptor with { Security = EndpointTransportSecurity.HttpsCustomCertificate },
                    secret: null,
                    customCaCertificate: ca.Export(X509ContentType.Cert),
                    insecureHttpAcknowledgedAtUtc: null));
            }

            Assert.IsNull(await certificateStore.GetAsync("office-ca"));
            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.IsNull(persisted.CertificateReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateClearingSecretSucceedsWhenOrphanedSecretCannotBeDeleted()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor descriptor = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));

        try
        {
            await coordinator.ProvisionAsync(descriptor, "secret-value", null, null);
            using (FileStream blocker = new(paths.EndpointSecretsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                EndpointRecord updated = await coordinator.UpdateAsync(
                    descriptor.Id,
                    descriptor,
                    string.Empty,
                    customCaCertificate: null,
                    insecureHttpAcknowledgedAtUtc: null);

                Assert.IsNull(updated.SecretReference);
                Assert.AreEqual(
                    "secret-value",
                    await secretStore.GetAsync("office-secret"));
            }

            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.IsNull(persisted.SecretReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task UpdateRemovingCustomCaSucceedsWhenOrphanedCertificateCannotBeDeleted()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointStore endpointStore = new(paths);
        EndpointSecretStore secretStore = new(paths);
        EndpointCertificateStore certificateStore = new(paths);
        EndpointProvisioningCoordinator coordinator = new(endpointStore, secretStore, certificateStore);
        EndpointDescriptor custom = EndpointUriNormalizer.CreateRemoteDescriptor(
                new EndpointId("office"),
                "Office",
                new Uri("https://office.example.test"))
            with { Security = EndpointTransportSecurity.HttpsCustomCertificate };
        EndpointDescriptor systemTrust = EndpointUriNormalizer.CreateRemoteDescriptor(
            new EndpointId("office"),
            "Office",
            new Uri("https://office.example.test"));
        using X509Certificate2 ca = CreateCaCertificate();

        try
        {
            await coordinator.ProvisionAsync(custom, null, ca.Export(X509ContentType.Cert), null);
            using (FileStream blocker = new(paths.EndpointCertificatesFile, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                EndpointRecord updated = await coordinator.UpdateAsync(
                    custom.Id,
                    systemTrust,
                    secret: null,
                    customCaCertificate: null,
                    insecureHttpAcknowledgedAtUtc: null);

                Assert.IsNull(updated.CertificateReference);
                Assert.IsNotNull(await certificateStore.GetAsync("office-ca"));
            }

            EndpointRecord persisted = (await endpointStore.LoadAsync()).Endpoints.Single();
            Assert.IsNull(persisted.CertificateReference);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreLoadReturnsFirstRunWhenFileIsMissing()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.FirstRun, loaded.Status);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
            Assert.IsNull(loaded.Message);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CorruptCertificateStoreJsonIsQuarantined()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(paths.EndpointCertificatesFile, "{not-json");
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
            Assert.IsFalse(File.Exists(paths.EndpointCertificatesFile));
            Assert.AreEqual(
                1,
                Directory.GetFiles(paths.LocalRoot, "endpoint-certificates.json.corrupt-*").Length);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesInvalidSchemaVersion()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            "{\"schemaVersion\":999,\"certificates\":{}}");
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesInvalidBase64Entry()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                certificates = new Dictionary<string, string> { ["office"] = "not-base64!" }
            }));
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesUnparseableCertificateBytes()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                certificates = new Dictionary<string, string>
                {
                    ["office"] = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5 })
                }
            }));
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesNonCaCertificateEntry()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        using X509Certificate2 leaf = CreateLeafCertificate();
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                certificates = new Dictionary<string, string>
                {
                    ["office"] = Convert.ToBase64String(leaf.Export(X509ContentType.Cert))
                }
            }));
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesDuplicateReferences()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        using X509Certificate2 ca = CreateCaCertificate();
        string encoded = Convert.ToBase64String(ca.Export(X509ContentType.Cert));
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                certificates = new Dictionary<string, string>
                {
                    ["Office"] = encoded,
                    ["office"] = encoded
                }
            }));
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreQuarantinesOversizedFile()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllBytesAsync(paths.EndpointCertificatesFile, new byte[(512 * 1024) + 1]);
        EndpointCertificateStore store = new(paths);

        try
        {
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
            Assert.IsFalse(File.Exists(paths.EndpointCertificatesFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task CertificateStoreLoadReportsReadFailedWhenFileIsLocked()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.EndpointCertificatesFile,
            "{\"schemaVersion\":1,\"certificates\":{}}");
        EndpointCertificateStore store = new(paths);

        try
        {
            using FileStream blocker = new(
                paths.EndpointCertificatesFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            EndpointCertificateStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointCertificateStoreLoadStatus.ReadFailed, loaded.Status);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Certificates.Count);
            Assert.IsNotNull(loaded.Message);
            Assert.IsTrue(File.Exists(paths.EndpointCertificatesFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task SecretStoreLoadReturnsFirstRunWhenFileIsMissing()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        EndpointSecretStore store = new(paths);

        try
        {
            EndpointSecretStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointSecretStoreLoadStatus.FirstRun, loaded.Status);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Secrets.Count);
            Assert.IsNull(loaded.Message);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [TestMethod]
    public async Task SecretStoreLoadReportsReadFailedWhenFileIsLocked()
    {
        string root = CreateRoot();
        AppPaths paths = new(Path.Combine(root, "local"), Path.Combine(root, "program"));
        paths.EnsureDirectories();
        await File.WriteAllTextAsync(
            paths.EndpointSecretsFile,
            "{\"schemaVersion\":1,\"secrets\":{}}");
        EndpointSecretStore store = new(paths);

        try
        {
            using FileStream blocker = new(
                paths.EndpointSecretsFile,
                FileMode.Open,
                FileAccess.Read,
                FileShare.None);
            EndpointSecretStoreLoadResult loaded = await store.LoadAsync();

            Assert.AreEqual(EndpointSecretStoreLoadStatus.ReadFailed, loaded.Status);
            Assert.IsFalse(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Secrets.Count);
            Assert.IsNotNull(loaded.Message);
            Assert.IsTrue(File.Exists(paths.EndpointSecretsFile));
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    private static X509Certificate2 CreateCaCertificate(string subject = "CN=ClashTray Recovery CA") =>
        TestCertificateAuthority.Create(subject);

    private static X509Certificate2 CreateLeafCertificate()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new(
            "CN=ClashTray Recovery Leaf",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1));
    }

    private static string CreateRoot() => Path.Combine(
        Path.GetTempPath(),
        "ClashTrayTests",
        Guid.NewGuid().ToString("N"));

    private static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
