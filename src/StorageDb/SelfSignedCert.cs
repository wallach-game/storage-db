using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace StorageDb;

/// <summary>
/// Phones only allow camera access (and installing the app to the home screen) on trusted HTTPS.
/// On first run a small local CA is created; the HTTPS certificate is signed by it. Installing the
/// CA once on a phone (/ca.crt) makes the app trusted there. The server certificate is regenerated
/// when this machine's LAN addresses change; the CA stays, so phones keep trusting it.
/// </summary>
public static class SelfSignedCert
{
    public static X509Certificate2 LoadOrCreateCa(string pfxPath)
    {
        if (File.Exists(pfxPath))
        {
            var existing = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, null, X509KeyStorageFlags.Exportable);
            if (existing.HasPrivateKey && existing.NotAfter > DateTime.Now.AddYears(1)) return existing;
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN=storage-db local CA ({Dns.GetHostName()})", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using var ca = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20));
        File.WriteAllBytes(pfxPath, ca.Export(X509ContentType.Pfx));
        return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, null, X509KeyStorageFlags.Exportable);
    }

    public static X509Certificate2 LoadOrCreateServer(string pfxPath, X509Certificate2 ca)
    {
        var names = HostNames();
        if (File.Exists(pfxPath))
        {
            var existing = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, null);
            var san = existing.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
            var covered = san is null ? [] : san.EnumerateDnsNames()
                .Concat(san.EnumerateIPAddresses().Select(a => a.ToString())).ToHashSet();
            if (existing.Issuer == ca.Subject && existing.NotAfter > DateTime.Now.AddDays(30) && names.All(covered.Contains))
                return existing;
        }

        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=storage-db", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sanBuilder = new SubjectAlternativeNameBuilder();
        foreach (var n in names)
        {
            if (IPAddress.TryParse(n, out var ip)) sanBuilder.AddIpAddress(ip);
            else sanBuilder.AddDnsName(n);
        }
        req.CertificateExtensions.Add(sanBuilder.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        // Apple accepts at most 825 days for certificates trusted via a user-installed CA
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var signed = req.Create(ca, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(800), serial);
        using var withKey = signed.CopyWithPrivateKey(rsa);
        File.WriteAllBytes(pfxPath, withKey.Export(X509ContentType.Pfx));
        return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, null);
    }

    public static List<string> LanAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.Address.ToString())
            .Distinct().ToList();

    private static List<string> HostNames() =>
        ["localhost", "127.0.0.1", Dns.GetHostName(), .. LanAddresses()];
}
