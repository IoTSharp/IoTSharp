#nullable enable

using IoTSharp.Extensions.X509;
using System;
using System.Formats.Asn1;
using System.IO;
using Xunit;

namespace IoTSharp.Test.Devices.Certificates;

/// <summary>验证 SM2/SM3 根证书与设备证书的生成、保存和重新加载。</summary>
public sealed class Sm2CertificateFactoryTests
{
    /// <summary>验证根证书和客户端证书可以完成标准 X.509 编码往返。</summary>
    [Fact]
    public void CreateAndReloadSm2AuthorityAndClientCertificate()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"IoTSharp-Sm2CertificateFactoryTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var certificateFile = Path.Combine(directory, "sm2-ca.crt");
            var privateKeyFile = Path.Combine(directory, "sm2-ca.key");
            using var root = Sm2CertificateFactory.CreateRoot("C=CN,CN=IoTSharp SM2 Root,O=IoTSharp", certificateFile, privateKeyFile);
            var authority = Sm2CertificateFactory.TryLoadAuthority(certificateFile, privateKeyFile);
            Assert.NotNull(authority);
            using var reloadedRoot = authority!.Certificate;

            var issued = Sm2CertificateFactory.CreateClient(authority, "C=CN,CN=sm2-device,O=IoTSharp", root.NotAfter);
            using (issued.Certificate)
            {
                Assert.False(string.IsNullOrWhiteSpace(issued.PublicKey));
                Assert.Contains("BEGIN EC PRIVATE KEY", issued.PrivateKey, StringComparison.Ordinal);
                Assert.NotEqual(root.Thumbprint, issued.Certificate.Thumbprint);
                Assert.Equal("1.2.156.10197.1.501", issued.Certificate.SignatureAlgorithm.Value);
                var encodedParameters = issued.Certificate.PublicKey.EncodedParameters;
                Assert.NotNull(encodedParameters);
                var parameters = new AsnReader(encodedParameters.RawData, AsnEncodingRules.DER);
                Assert.Equal("1.2.156.10197.1.301", parameters.ReadObjectIdentifier());
                parameters.ThrowIfNotEmpty();
            }
        }
        finally
        {
            var absolute = Path.GetFullPath(directory);
            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (absolute.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(absolute))
            {
                Directory.Delete(absolute, recursive: true);
            }
        }
    }
}
