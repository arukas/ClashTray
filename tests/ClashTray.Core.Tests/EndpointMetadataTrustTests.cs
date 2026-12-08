using System.Text.Json;
using ClashTray.Contracts;
using ClashTray.Testing;

namespace ClashTray.Core.Tests;

[TestClass]
public sealed class EndpointMetadataTrustTests
{
    private static readonly bool[] Both = [false, true];

    public static IEnumerable<object[]> CatalogInputs() =>
        from security in new[] { EndpointTransportSecurity.HttpsSystemTrust, EndpointTransportSecurity.HttpsCustomCertificate,
            EndpointTransportSecurity.HttpExplicitlyConfirmed }
        from enabled in Both
        from hasSecret in Both
        from hasCa in Both
        select new object[] { security, enabled, hasSecret, hasCa };

    [TestMethod]
    [DynamicData(nameof(CatalogInputs))]
    public async Task StoredCertificateReferencesFollowTheTrustModeRegardlessOfAvailabilityOrSecret(
        EndpointTransportSecurity security, bool enabled, bool hasSecret, bool hasCa)
    {
        await using TestFixtureDirectory fixture = new();
        AppPaths paths = new(Path.Combine(fixture.Root, "user"), Path.Combine(fixture.Root, "service"));
        EndpointStore disk = new(paths);
        bool http = security == EndpointTransportSecurity.HttpExplicitlyConfirmed;
        string? secret = hasSecret ? "saved-secret" : null;
        string? ca = hasCa ? "saved-ca" : null;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, endpoints = new[]
        {
            new { id = "desk", displayName = "Desk", baseUri = http ? "http://desk.example.test/" : "https://desk.example.test/",
                security, isEnabled = enabled, secretReference = secret, certificateReference = ca,
                insecureHttpAcknowledgedAtUtc = http ? DateTimeOffset.UnixEpoch : (DateTimeOffset?)null }
        } });
        await File.WriteAllBytesAsync(paths.EndpointStoreFile, bytes);
        EndpointStoreLoadResult loaded = await disk.LoadAsync();
        if (hasCa == (security == EndpointTransportSecurity.HttpsCustomCertificate))
        {
            Assert.AreEqual(EndpointStoreLoadStatus.Loaded, loaded.Status);
            EndpointRecord row = loaded.Endpoints.Single();
            Assert.AreEqual(security, row.Descriptor.Security);
            Assert.AreEqual(enabled, row.Descriptor.IsEnabled);
            Assert.AreEqual(secret, row.SecretReference);
            Assert.AreEqual(ca, row.CertificateReference);
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(paths.EndpointStoreFile));
        }
        else
        {
            Assert.AreEqual(EndpointStoreLoadStatus.Recovered, loaded.Status);
            Assert.IsTrue(loaded.WasQuarantined);
            Assert.AreEqual(0, loaded.Endpoints.Count);
            string saved = Directory.GetFiles(Path.GetDirectoryName(paths.EndpointStoreFile)!,
                Path.GetFileName(paths.EndpointStoreFile) + ".corrupt-*").Single();
            CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(saved));
        }
    }
}
