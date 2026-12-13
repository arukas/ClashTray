using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace ClashTray.Core.Tests;

public sealed partial class EndpointProvisioningRecoveryTests
{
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
}
