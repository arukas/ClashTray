using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace ClashTray.Core;

internal static class EndpointCertificateValidator
{
    public static bool IsCertificateAuthority(X509Certificate2 certificate) =>
        certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .Any(extension => extension.CertificateAuthority)
        && certificate.Extensions
            .OfType<X509KeyUsageExtension>()
            .All(extension => (extension.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0);

    public static bool Validate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        X509Certificate2 customCaCertificate)
    {
        ArgumentNullException.ThrowIfNull(customCaCertificate);
        if (certificate is null)
        {
            return false;
        }

        const SslPolicyErrors nonChainErrors =
            SslPolicyErrors.RemoteCertificateNotAvailable
            | SslPolicyErrors.RemoteCertificateNameMismatch;
        if ((errors & nonChainErrors) != 0)
        {
            return false;
        }

        if (errors != SslPolicyErrors.None
            && (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0)
        {
            return false;
        }

        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using X509Chain customChain = new();
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.CustomTrustStore.Add(customCaCertificate);
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        customChain.ChainPolicy.DisableCertificateDownloads = true;
        if (chain is not null)
        {
            foreach (X509ChainElement element in chain.ChainElements)
            {
                customChain.ChainPolicy.ExtraStore.Add(element.Certificate);
            }
        }

        return customChain.Build(leaf);
    }
}
