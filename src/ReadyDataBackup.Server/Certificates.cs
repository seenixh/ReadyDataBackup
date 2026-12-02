using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>
/// HTTPS without buying a certificate: on first start the service creates a small private certificate authority
/// ("Ready Data Backup CA (TSERV)", valid 20 years) and uses it to sign the web server's certificate (valid 397 days,
/// renewed automatically, and re-issued when the machine's name or IP addresses change).
/// Install the CA certificate (download it from the sign-in page) on your PC/phone once and the browser trusts the
/// dashboard from then on; without it, the browser shows a warning you can click through — the connection is still
/// encrypted.
/// </summary>
public sealed class CertificateManager(AppPaths paths)
{
    private const int LeafDays = 397;
    private string CaFile => Path.Combine(paths.WebDir, "ca.pfx");
    private string LeafFile => paths.CertificateFile;

    private string CaPublicFile => Path.Combine(paths.WebDir, "ca.cer");

    /// <summary>Public CA certificate (DER), for installing on client devices. Needs no access to the private key.</summary>
    public byte[] ExportCaCertificate()
    {
        try
        {
            if (File.Exists(CaPublicFile) && File.Exists(CaFile)) return File.ReadAllBytes(CaPublicFile);
        }
        catch (IOException) { /* re-create below */ }
        using var ca = LoadOrCreateCa();
        var der = ca.Export(X509ContentType.Cert);
        try { File.WriteAllBytes(CaPublicFile, der); } catch { /* ignore */ }
        return der;
    }

    public X509Certificate2 GetServerCertificate()
    {
        Directory.CreateDirectory(paths.WebDir);
        if (File.Exists(LeafFile))
        {
            try
            {
                var leaf = X509CertificateLoader.LoadPkcs12FromFile(LeafFile, null);
                var why = RenewalReason(leaf);
                if (why == null) return leaf;
                EngineLog.Info($"Renewing the web server certificate: {why}");
                leaf.Dispose();
            }
            catch (Exception ex)
            {
                EngineLog.Warn("The web server certificate could not be loaded and will be re-created: " + ex.Message);
            }
        }
        using var ca = LoadOrCreateCa();
        return IssueLeaf(ca);
    }

    /// <summary>Null when the certificate is fine, otherwise why it should be replaced.</summary>
    public static string? RenewalReason(X509Certificate2 leaf)
    {
        if (!leaf.HasPrivateKey) return "no private key";
        if (leaf.NotAfter.ToUniversalTime() - DateTime.UtcNow < TimeSpan.FromDays(30)) return "it expires " + leaf.NotAfter.ToString("yyyy-MM-dd");
        var san = leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san == null) return "no subject alternative names";
        var dns = san.EnumerateDnsNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ips = san.EnumerateIPAddresses().ToHashSet();
        var missingName = HostNames().FirstOrDefault(n => !dns.Contains(n));
        if (missingName != null) return $"the name '{missingName}' is not covered";
        var missingIp = LocalAddresses().FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !ips.Contains(a));
        if (missingIp != null) return $"the address {missingIp} is not covered";
        return null;
    }

    private X509Certificate2 LoadOrCreateCa()
    {
        if (File.Exists(CaFile))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(CaFile, null);
                if (existing.HasPrivateKey && existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(LeafDays)) return existing;
                existing.Dispose();
            }
            catch (Exception ex)
            {
                EngineLog.Warn("The certificate authority file could not be loaded and will be re-created: " + ex.Message);
            }
        }

        using var key = RSA.Create(3072);
        var req = new CertificateRequest($"CN=Ready Data Backup CA ({Environment.MachineName}), O=Ready Data Backup", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var ca = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
        var pfx = ca.Export(X509ContentType.Pkcs12);
        WriteSecretFile(CaFile, pfx);
        try { File.WriteAllBytes(CaPublicFile, ca.Export(X509ContentType.Cert)); } catch { /* ignore */ }
        EngineLog.Info($"Created the web dashboard certificate authority (thumbprint {ca.Thumbprint})");
        // Old leaf certificates were signed by a different CA.
        try { File.Delete(LeafFile); } catch { /* ignore */ }
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    private X509Certificate2 IssueLeaf(X509Certificate2 ca)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={Environment.MachineName}, O=Ready Data Backup", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in HostNames()) san.AddDnsName(n);
        foreach (var ip in LocalAddresses()) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        var now = DateTimeOffset.UtcNow;
        var notAfter = now.AddDays(LeafDays);
        if (notAfter > ca.NotAfter) notAfter = ca.NotAfter;
        using var issued = req.Create(ca, now.AddDays(-1), notAfter, serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        var pfx = withKey.Export(X509ContentType.Pkcs12);
        WriteSecretFile(LeafFile, pfx);
        EngineLog.Info($"Issued web server certificate for {string.Join(", ", HostNames())} and {LocalAddresses().Count} address(es), valid until {notAfter:yyyy-MM-dd}");
        // Re-load so the private key is a normal (non-ephemeral) key that SChannel can use.
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }

    public static List<string> HostNames()
    {
        var names = new List<string> { Environment.MachineName.ToLowerInvariant(), Environment.MachineName.ToLowerInvariant() + ".local", "localhost" };
        try
        {
            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            if (!string.IsNullOrWhiteSpace(domain)) names.Add($"{Environment.MachineName}.{domain}".ToLowerInvariant());
        }
        catch { /* ignore */ }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>IPv4 and routable IPv6 addresses of this machine's active network adapters, plus loopback.</summary>
    public static List<IPAddress> LocalAddresses()
    {
        var list = new List<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    var a = ua.Address;
                    if (a.AddressFamily == AddressFamily.InterNetwork ||
                        (a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal && !a.IsIPv6SiteLocal))
                        list.Add(a);
                }
            }
        }
        catch { /* ignore */ }
        return list.Distinct().ToList();
    }

    /// <summary>Private keys: readable by SYSTEM and Administrators only.</summary>
    private static void WriteSecretFile(string path, byte[] bytes)
    {
        File.WriteAllBytes(path, bytes);
        // Unelevated (development) runs would lock themselves out.
        if (!Elevation.IsElevated) return;
        try
        {
            var fi = new FileInfo(path);
            var sec = new System.Security.AccessControl.FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
                sec.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new System.Security.Principal.SecurityIdentifier(sid, null),
                    System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            fi.SetAccessControl(sec);
        }
        catch (Exception ex)
        {
            EngineLog.Debug($"Could not restrict access to {path}: {ex.Message}");
        }
    }
}
