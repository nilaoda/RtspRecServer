using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RtspRecServer.Server.Services;

internal sealed record HttpsCertificateInfo(
    X509Certificate2 Certificate,
    string CertificatePath,
    string PublicCertificatePath,
    string Fingerprint,
    bool Generated);

/// <summary>
/// 为内置 HTTPS 服务准备自签证书。证书首次启用时生成并持久化到程序目录；
/// 程序目录不可写时回退到用户数据目录或临时目录。浏览器首次访问会提示不受信任，
/// 由用户手动继续访问或安装 https-cert.cer 信任。
/// </summary>
internal static class HttpsCertificateService
{
    public const string CertificateFileName = "https-cert.pfx";
    public const string PublicCertificateFileName = "https-cert.cer";
    private const int ValidDays = 825;
    private const int RenewBeforeDays = 30;
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public static HttpsCertificateInfo EnsureCertificate(string basePath, IEnumerable<string?> configuredHosts) =>
        EnsureCertificate([basePath, .. GetFallbackDirectories()], configuredHosts);

    internal static HttpsCertificateInfo EnsureCertificate(
        IEnumerable<string> certificateDirectories,
        IEnumerable<string?> configuredHosts)
    {
        var hosts = configuredHosts
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Select(host => host!.Trim())
            .ToArray();

        var tried = new List<string>();
        foreach (var directory in certificateDirectories
                     .Select(Path.GetFullPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            tried.Add(directory);
            var pfxPath = Path.Combine(directory, CertificateFileName);
            var publicPath = Path.Combine(directory, PublicCertificateFileName);

            if (File.Exists(pfxPath) && TryLoadCertificate(pfxPath, hosts, out var existing))
            {
                if (File.Exists(publicPath))
                {
                    return new(existing, pfxPath, publicPath, Fingerprint(existing), false);
                }
                if (TryWritePublicCertificate(existing, publicPath))
                {
                    return new(existing, pfxPath, publicPath, Fingerprint(existing), false);
                }
                existing.Dispose();
            }

            if (!TryPrepareDirectory(directory))
            {
                continue;
            }

            using var created = CreateCertificate(hosts);
            SaveCertificate(created, pfxPath);
            WritePublicCertificate(created, publicPath);
            var certificate = LoadCertificate(pfxPath);
            return new(certificate, pfxPath, publicPath, Fingerprint(certificate), true);
        }

        throw new InvalidOperationException($"无法在可写目录中保存 HTTPS 证书（已尝试: {string.Join(", ", tried)}）");
    }

    private static IEnumerable<string> GetFallbackDirectories()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "RtspRecServer");
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            yield return Path.Combine(userProfile, ".rtsprec");
        }

        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp))
        {
            var user = new string(Environment.UserName
                .Select(ch => char.IsLetterOrDigit(ch) ? ch : '_')
                .ToArray());
            yield return Path.Combine(temp, $"RtspRecServer-{(user.Length > 0 ? user : "user")}");
        }
    }

    private static bool TryPrepareDirectory(string directory)
    {
        try
        {
            var created = !Directory.Exists(directory);
            Directory.CreateDirectory(directory);
            if (created && !OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch
                {
                    // 某些文件系统不支持 Unix 权限位时忽略
                }
            }

            var probePath = Path.Combine(directory, $".write-test-{Guid.NewGuid():N}");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWritePublicCertificate(X509Certificate2 certificate, string path)
    {
        try
        {
            WritePublicCertificate(certificate, path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLoadCertificate(string path, string[] hosts, out X509Certificate2 certificate)
    {
        certificate = null!;
        try
        {
            var loaded = LoadCertificate(path);
            if (!loaded.HasPrivateKey ||
                loaded.NotAfter <= DateTimeOffset.UtcNow.AddDays(RenewBeforeDays) ||
                !CoversConfiguredHosts(loaded, hosts))
            {
                loaded.Dispose();
                return false;
            }
            certificate = loaded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static X509Certificate2 LoadCertificate(string path) =>
        X509CertificateLoader.LoadPkcs12FromFile(path, null);

    private static void SaveCertificate(X509Certificate2 certificate, string path)
    {
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pkcs12));
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // 某些文件系统不支持 Unix 权限位时忽略
            }
        }
    }

    private static void WritePublicCertificate(X509Certificate2 certificate, string path)
    {
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Cert));
    }

    private static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));

    private static X509Certificate2 CreateCertificate(string[] hosts)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName("CN=RtspRecServer"),
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyCertSign,
            true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(ServerAuthOid) },
            false));

        var san = new SubjectAlternativeNameBuilder();
        foreach (var dnsName in CollectDnsNames(hosts))
        {
            san.AddDnsName(dnsName);
        }
        foreach (var address in CollectAddresses(hosts))
        {
            san.AddIpAddress(address);
        }
        request.CertificateExtensions.Add(san.Build());

        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(ValidDays));
    }

    private static HashSet<string> CollectDnsNames(string[] hosts)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost" };
        AddDnsName(names, Environment.MachineName);
        foreach (var raw in hosts)
        {
            var host = NormalizeHost(raw);
            if (host.Length > 0 && !IPAddress.TryParse(host, out _))
            {
                AddDnsName(names, host);
            }
        }
        return names;
    }

    private static void AddDnsName(HashSet<string> names, string? value)
    {
        var trimmed = value?.Trim();
        if (!string.IsNullOrEmpty(trimmed) && trimmed.Length <= 253 &&
            Uri.CheckHostName(trimmed) == UriHostNameType.Dns)
        {
            names.Add(trimmed);
        }
    }

    private static HashSet<IPAddress> CollectAddresses(string[] hosts)
    {
        var addresses = new HashSet<IPAddress>();
        AddAddress(addresses, IPAddress.Loopback);
        AddAddress(addresses, IPAddress.IPv6Loopback);

        foreach (var raw in hosts)
        {
            var host = NormalizeHost(raw);
            if (IPAddress.TryParse(host, out var configured))
            {
                AddAddress(addresses, configured);
            }
        }

        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                    networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    AddAddress(addresses, unicast.Address);
                }
            }
        }
        catch
        {
            // 无法枚举网卡时仍保留回环与显式配置的地址
        }

        return addresses;
    }

    private static void AddAddress(HashSet<IPAddress> addresses, IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if ((address.AddressFamily == AddressFamily.InterNetworkV6 &&
             (address.IsIPv6LinkLocal || address.IsIPv6Multicast)) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any))
        {
            return;
        }
        addresses.Add(address);
    }

    private static bool CoversConfiguredHosts(X509Certificate2 certificate, string[] hosts)
    {
        var dnsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new HashSet<IPAddress>();
        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san is not null)
        {
            foreach (var dnsName in san.EnumerateDnsNames())
            {
                dnsNames.Add(dnsName);
            }
            foreach (var address in san.EnumerateIPAddresses())
            {
                var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                addresses.Add(normalized);
            }
        }

        if (!dnsNames.Contains("localhost"))
        {
            return false;
        }

        foreach (var raw in hosts)
        {
            var host = NormalizeHost(raw);
            if (host.Length == 0)
            {
                continue;
            }
            if (IPAddress.TryParse(host, out var address))
            {
                if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                {
                    continue;
                }
                var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                if (!addresses.Contains(normalized))
                {
                    return false;
                }
            }
            else if (!dnsNames.Contains(host))
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizeHost(string? raw)
    {
        var host = (raw ?? string.Empty).Trim();
        if (host.StartsWith('[') && host.EndsWith(']') && host.Length >= 3)
        {
            host = host[1..^1];
        }
        return host;
    }
}
