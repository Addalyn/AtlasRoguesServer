using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace AtlasRoguesServer.Crypto;

/// <summary>
/// Generates or loads a self-signed X.509 certificate matching the hardcoded TLS SNI target
/// ("atlasrogues.triongames.com") used by Mirror.Websocket / Ninja.WebSockets in Atlas Rogues.
/// Works natively on both Windows (Schannel) and Linux/macOS (OpenSSL).
/// </summary>
public static class CertificateHelper
{
    public const string ExpectedClientHostname = "atlasrogues.triongames.com";

    private static X509KeyStorageFlags PlatformKeyStorageFlags =>
        OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet
            : X509KeyStorageFlags.EphemeralKeySet;

    public static X509Certificate2 LoadOrCreateCertificate(string pfxPath, string cerPath, string password)
    {
        string? pfxDir = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrEmpty(pfxDir))
        {
            Directory.CreateDirectory(pfxDir);
        }

        string? cerDir = Path.GetDirectoryName(cerPath);
        if (!string.IsNullOrEmpty(cerDir))
        {
            Directory.CreateDirectory(cerDir);
        }

        string pemPath = Path.ChangeExtension(cerPath, ".crt");

        if (File.Exists(pfxPath))
        {
            X509Certificate2 existing = X509CertificateLoader.LoadPkcs12FromFile(
                pfxPath,
                password,
                PlatformKeyStorageFlags);

            if (existing.NotAfter > DateTimeOffset.UtcNow.AddDays(7))
            {
                EnsurePublicCertFiles(existing, cerPath, pemPath);
                return existing;
            }

            existing.Dispose();
        }

        using RSA rsa = RSA.Create(2048);
        var subject = new X500DistinguishedName($"CN={ExpectedClientHostname}, O=AtlasRogues Local Emulator");
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign,
                critical: true));

        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, // Server Authentication
                critical: false));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName(ExpectedClientHostname);
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(5);

        using X509Certificate2 generated = request.CreateSelfSigned(notBefore, notAfter);

        byte[] pfxBytes = generated.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(pfxPath, pfxBytes);
        EnsurePublicCertFiles(generated, cerPath, pemPath);

        return X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            password,
            PlatformKeyStorageFlags);
    }

    private static void EnsurePublicCertFiles(X509Certificate2 cert, string cerPath, string pemPath)
    {
        if (!File.Exists(cerPath))
        {
            File.WriteAllBytes(cerPath, cert.Export(X509ContentType.Cert));
        }

        if (!File.Exists(pemPath))
        {
            File.WriteAllText(pemPath, cert.ExportCertificatePem());
        }
    }
}
