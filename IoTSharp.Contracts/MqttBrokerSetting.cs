using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

namespace IoTSharp.Contracts
{
    public class MqttBrokerSetting
    {
        public int Port { get; set; } = 1883;
        public string BindAddress { get; set; } = "0.0.0.0";
        public int TlsPort { get; set; } = 8883;
        public bool EnableTls { get; set; } = false;
        public SslProtocols SslProtocol { get; set; } = SslProtocols.Tls12;

        X509Certificate2? _CACertificate;
        public X509Certificate2? CACertificate
        {
            get
            {
                if (_CACertificate == null && EnableTls)
                {
                    if (System.IO.File.Exists(CACertificateFile) && System.IO.File.Exists(CAPrivateKeyFile))
                    {
                        _CACertificate = X509Certificate2.CreateFromPemFile(CACertificateFile, CAPrivateKeyFile);
                    }
                }
                return _CACertificate;


            }
        }

        X509Certificate2? _BrokerCertificate;
        public X509Certificate2? BrokerCertificate
        {
            get
            {
                if (_BrokerCertificate == null && EnableTls)
                {
                    if (System.IO.File.Exists(CertificateFile) && System.IO.File.Exists(PrivateKeyFile))
                    {
                        _BrokerCertificate = X509Certificate2.CreateFromPemFile(CertificateFile, PrivateKeyFile);
                    }
                }
                return _BrokerCertificate;
            }
        }

        X509Certificate2? _Sm2CACertificate;
        /// <summary>
        /// 国密根证书的公开证书部分。私钥只由证书签发器读取，MQTT 信任链不加载私钥。
        /// </summary>
        public X509Certificate2? Sm2CACertificate
        {
            get
            {
                if (_Sm2CACertificate == null && EnableSm2Certificates && System.IO.File.Exists(Sm2CACertificateFile))
                {
                    _Sm2CACertificate = X509Certificate2.CreateFromPemFile(Sm2CACertificateFile);
                }
                return _Sm2CACertificate;
            }
        }
        public string CACertificateFile { get; set; } = "security/ca.crt";
        public string CAPrivateKeyFile { get; set; } = "security/ca.key";
        /// <summary>
        /// 国密 SM2 根证书文件。该信任根用于设备证书签发和客户端证书链校验。
        /// </summary>
        public string Sm2CACertificateFile { get; set; } = "security/sm2-ca.crt";
        /// <summary>国密 SM2 根证书私钥文件。</summary>
        public string Sm2CAPrivateKeyFile { get; set; } = "security/sm2-ca.key";
        /// <summary>是否启用国密设备证书档案。</summary>
        public bool EnableSm2Certificates { get; set; } = true;
        public string CertificateFile { get; set; } = "security/server.crt";
        public string PrivateKeyFile { get; set; } = "security/server.key";
        public string DomainName { get; set; } = "http://localhost/";
    }
}
