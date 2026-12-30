using System.Net;
using System.Security.Cryptography.X509Certificates;
using RtspRecServer.Server.Services;

namespace RtspRecServer.Tests.Services;

public class HttpsCertificateServiceTests
{
    [Fact]
    public void EnsureCertificate_CreatesPersistentCertificateAndReusesIt()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rtsprec-https-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var first = HttpsCertificateService.EnsureCertificate(directory, ["0.0.0.0", "myrtsp.local"]);
            using var firstCert = first.Certificate;
            Assert.True(first.Generated);
            Assert.True(File.Exists(first.CertificatePath));
            Assert.True(File.Exists(first.PublicCertificatePath));
            Assert.True(firstCert.HasPrivateKey);
            Assert.Equal("CN=RtspRecServer", firstCert.Subject);
            Assert.True(firstCert.NotAfter > DateTimeOffset.UtcNow.AddDays(700));

            var san = firstCert.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains("localhost", san.EnumerateDnsNames());
            Assert.Contains("myrtsp.local", san.EnumerateDnsNames());
            Assert.Contains(IPAddress.Loopback, san.EnumerateIPAddresses());
            Assert.Contains(IPAddress.IPv6Loopback, san.EnumerateIPAddresses());

            var second = HttpsCertificateService.EnsureCertificate(directory, ["0.0.0.0", "myrtsp.local"]);
            using var secondCert = second.Certificate;
            Assert.False(second.Generated);
            Assert.Equal(first.Fingerprint, second.Fingerprint);
            Assert.Equal(firstCert.RawData, secondCert.RawData);

            var third = HttpsCertificateService.EnsureCertificate(directory, ["192.0.2.10"]);
            using var thirdCert = third.Certificate;
            Assert.True(third.Generated);
            Assert.NotEqual(first.Fingerprint, third.Fingerprint);
            var thirdSan = thirdCert.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains(IPAddress.Parse("192.0.2.10"), thirdSan.EnumerateIPAddresses());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void EnsureCertificate_FallsBackWhenPrimaryDirectoryIsNotWritable()
    {
        var directory = Path.Combine(Path.GetTempPath(), "rtsprec-https-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // 用普通文件占用首选目录路径，跨平台模拟程序目录不可写
            var blocked = Path.Combine(directory, "program");
            File.WriteAllText(blocked, "not a directory");
            var fallback = Path.Combine(directory, "data");

            var info = HttpsCertificateService.EnsureCertificate([blocked, fallback], ["0.0.0.0"]);
            using var certificate = info.Certificate;

            Assert.True(info.Generated);
            Assert.Equal(Path.GetFullPath(fallback), Path.GetDirectoryName(info.CertificatePath));
            Assert.Equal(Path.GetFullPath(fallback), Path.GetDirectoryName(info.PublicCertificatePath));
            Assert.True(File.Exists(info.CertificatePath));
            Assert.True(File.Exists(info.PublicCertificatePath));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
