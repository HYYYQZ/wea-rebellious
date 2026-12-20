using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
namespace Wea;
[SupportedOSPlatform("windows")]
internal static class DesktopPairingCertificate
{
    internal static readonly Guid ProductIdentity = new("9e096955-cf63-42df-b781-b61a1356e227");
    internal static X509Certificate2 CreateBusiness(DateTimeOffset now) =>
        CreateCore(ProductIdentity, now, TimeSpan.FromDays(30));

    // Same short-lived TLS leaf and offer pin as legacy. Only the key survives renewal.
    internal static X509Certificate2 Create(Guid desktopProfile, DateTimeOffset now) =>
        CreateCore(desktopProfile, now, TimeSpan.FromMinutes(3));

    private static X509Certificate2 CreateCore(Guid desktopProfile, DateTimeOffset now, TimeSpan validity)
    {
        using var key = DesktopIdentity.OpenOrCreate(desktopProfile);
        var request = new CertificateRequest("CN=wea-first-setup", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        return request.CreateSelfSigned(now.AddMinutes(-1), now.Add(validity));
    }
}
