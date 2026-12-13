using Org.BouncyCastle.Asn1.Pkcs;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Extension;
using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace IoTSharp.Extensions.X509
{
    /// <summary>
    /// 国密 SM2/SM3 证书生成和读取辅助类。证书内容使用标准 X.509 编码。
    /// </summary>
    public static class Sm2CertificateFactory
    {
        private const string Sm2CurveName = "sm2p256v1";
        // Portable.BouncyCastle 1.9.0 does not register the SM3WITHSM2 alias, so use the GM/T OID directly.
        private const string Sm2SignatureAlgorithm = "1.2.156.10197.1.501";

        /// <summary>
        /// 生成一个 SM2 自签名根证书及其 PEM 私钥。
        /// </summary>
        /// <param name="subjectName">根证书主题。</param>
        /// <param name="certificateFile">证书输出路径。</param>
        /// <param name="privateKeyFile">私钥输出路径。</param>
        /// <returns>带私钥的根证书。</returns>
        public static X509Certificate2 CreateRoot(string subjectName, string certificateFile, string privateKeyFile)
        {
            var authority = GenerateAuthority(subjectName, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddYears(15));
            SavePem(authority.Certificate, authority.PrivateKey, certificateFile, privateKeyFile);
            return authority.Certificate;
        }

        /// <summary>
        /// 从 PEM 文件读取 SM2 根证书及其私钥。
        /// </summary>
        /// <param name="certificateFile">证书路径。</param>
        /// <param name="privateKeyFile">私钥路径。</param>
        /// <returns>根证书及 BC 私钥，文件不存在或格式无效时返回 null。</returns>
        public static Sm2Authority TryLoadAuthority(string certificateFile, string privateKeyFile)
        {
            try
            {
                if (!File.Exists(certificateFile) || !File.Exists(privateKeyFile))
                {
                    return null;
                }

                var parser = new X509CertificateParser();
                var certificate = parser.ReadCertificate(File.ReadAllBytes(certificateFile));
                using var reader = File.OpenText(privateKeyFile);
                var keyPair = new PemReader(reader).ReadObject() as AsymmetricCipherKeyPair;
                if (keyPair == null)
                {
                    return null;
                }

                return new Sm2Authority(ToDotNetCertificate(certificate), keyPair.Private);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 为设备生成由 SM2 根证书签发的客户端证书。
        /// </summary>
        /// <param name="authority">SM2 根证书和私钥。</param>
        /// <param name="subjectName">设备证书主题。</param>
        /// <param name="notAfter">证书到期时间。</param>
        /// <returns>客户端证书、PEM 公钥和 PEM 私钥。</returns>
        public static Sm2CertificateIssue CreateClient(Sm2Authority authority, string subjectName, DateTime notAfter)
        {
            if (authority == null)
            {
                throw new InvalidOperationException("SM2 certificate authority is not configured.");
            }

            var keyPair = GenerateKeyPair();
            var random = new SecureRandom();
            var generator = new X509V3CertificateGenerator();
            generator.SetSerialNumber(BigInteger.ProbablePrime(128, new Random()));
            generator.SetIssuerDN(new X509Name(authority.Certificate.Subject));
            generator.SetSubjectDN(new X509Name(subjectName));
            generator.SetNotBefore(DateTime.UtcNow.AddMinutes(-1));
            generator.SetNotAfter(notAfter);
            generator.SetPublicKey(keyPair.Public);
            generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(false));
            generator.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.DigitalSignature | KeyUsage.KeyAgreement));
            generator.AddExtension(X509Extensions.SubjectKeyIdentifier, false, new SubjectKeyIdentifierStructure(keyPair.Public));
            generator.AddExtension(X509Extensions.AuthorityKeyIdentifier, false, new AuthorityKeyIdentifierStructure(new X509CertificateParser().ReadCertificate(authority.Certificate.RawData)));
            var certificate = generator.Generate(new Asn1SignatureFactory(Sm2SignatureAlgorithm, authority.PrivateKey, random));
            var publicPem = ExportCertificatePem(certificate);
            var privatePem = ExportPrivateKeyPem(keyPair.Private);
            return new Sm2CertificateIssue(ToDotNetCertificate(certificate), publicPem, privatePem, certificate.SerialNumber.ToString(16));
        }

        /// <summary>
        /// 导出 BC 证书为 PEM。
        /// </summary>
        public static string ExportCertificatePem(Org.BouncyCastle.X509.X509Certificate certificate)
        {
            var builder = new StringBuilder();
            builder.AppendLine("-----BEGIN CERTIFICATE-----");
            builder.AppendLine(Convert.ToBase64String(certificate.GetEncoded(), Base64FormattingOptions.InsertLineBreaks));
            builder.AppendLine("-----END CERTIFICATE-----");
            return builder.ToString();
        }

        /// <summary>
        /// 导出 SM2 私钥为 PKCS#8 PEM。
        /// </summary>
        public static string ExportPrivateKeyPem(AsymmetricKeyParameter privateKey)
        {
            using var writer = new StringWriter();
            var pemWriter = new PemWriter(writer);
            pemWriter.WriteObject(privateKey);
            pemWriter.Writer.Flush();
            return writer.ToString();
        }

        private static Sm2Authority GenerateAuthority(string subjectName, DateTime notBefore, DateTime notAfter)
        {
            var keyPair = GenerateKeyPair();
            var generator = new X509V3CertificateGenerator();
            generator.SetSerialNumber(BigInteger.ProbablePrime(128, new Random()));
            generator.SetIssuerDN(new X509Name(subjectName));
            generator.SetSubjectDN(new X509Name(subjectName));
            generator.SetNotBefore(notBefore);
            generator.SetNotAfter(notAfter);
            generator.SetPublicKey(keyPair.Public);
            generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(0));
            generator.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign | KeyUsage.DigitalSignature));
            generator.AddExtension(X509Extensions.SubjectKeyIdentifier, false, new SubjectKeyIdentifierStructure(keyPair.Public));
            var certificate = generator.Generate(new Asn1SignatureFactory(Sm2SignatureAlgorithm, keyPair.Private, new SecureRandom()));
            return new Sm2Authority(ToDotNetCertificate(certificate), keyPair.Private);
        }

        private static AsymmetricCipherKeyPair GenerateKeyPair()
        {
            var curve = ECNamedCurveTable.GetByName(Sm2CurveName);
            var generator = new ECKeyPairGenerator();
            generator.Init(new ECKeyGenerationParameters(new ECDomainParameters(curve.Curve, curve.G, curve.N, curve.H), new SecureRandom()));
            return generator.GenerateKeyPair();
        }

        private static void SavePem(X509Certificate2 certificate, AsymmetricKeyParameter privateKey, string certificateFile, string privateKeyFile)
        {
            File.WriteAllText(certificateFile, certificate.ExportCertificatePem());
            File.WriteAllText(privateKeyFile, ExportPrivateKeyPem(privateKey));
        }

        private static X509Certificate2 ToDotNetCertificate(Org.BouncyCastle.X509.X509Certificate certificate) =>
            new(certificate.GetEncoded());

    }

    /// <summary>SM2 根证书及 BC 私钥。</summary>
    public sealed record Sm2Authority(X509Certificate2 Certificate, AsymmetricKeyParameter PrivateKey);

    /// <summary>SM2 设备证书签发结果。</summary>
    public sealed record Sm2CertificateIssue(X509Certificate2 Certificate, string PublicKey, string PrivateKey, string SerialNumber);
}
