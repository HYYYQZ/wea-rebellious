using System;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Wea;
[SupportedOSPlatform("windows")]
internal static class DesktopIdentity
{
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    // This app-owned name is local to the Windows user. Do not use a network address or machine name.
    internal static ECDsaCng OpenOrCreate(Guid profileId)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Missing desktop profile", nameof(profileId));
        var name = KeyName(profileId);
        if (!CngKey.Exists(name, Provider))
        {
            try
            {
                using var created = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
                {
                    Provider = Provider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing,
                });
            }
            catch (CryptographicException) when (CngKey.Exists(name, Provider))
            {
                // Another instance won creation. Do not replace its key.
            }
        }
        using var key = CngKey.Open(name, Provider);
        if (key.Algorithm != CngAlgorithm.ECDsaP256 || key.ExportPolicy != CngExportPolicies.None)
            throw new CryptographicException("Unexpected desktop identity key policy");
        return new ECDsaCng(key);
    }

    internal static string KeyName(Guid id) => "WEA.DesktopIdentity.v1." + id.ToString("N");
    internal static string Fingerprint(ECDsa key) =>
        Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
}

