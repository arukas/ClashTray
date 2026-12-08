using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ClashTray.Testing;

internal static class TestCertificateAuthority
{
    internal static X509Certificate2 Create(
        string subject,
        X509KeyUsageFlags usage = X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
        DateTimeOffset? start = null,
        DateTimeOffset? end = null)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(start ?? now.AddMinutes(-1), end ?? now.AddHours(1));
    }

    internal static X509Certificate2 Issue(CertificateRequest request, X509Certificate2 issuer, byte[] serialNumber) =>
        request.Create(issuer, issuer.NotBefore.ToUniversalTime(), issuer.NotAfter.ToUniversalTime(), serialNumber);
}
