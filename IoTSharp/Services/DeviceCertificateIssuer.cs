using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions.X509;
using System;
using System.Security.Cryptography.X509Certificates;

namespace IoTSharp.Services
{
    /// <summary>
    /// 使用平台内部 CA 为设备签发 X.509 客户端证书。
    /// </summary>
    public static class DeviceCertificateIssuer
    {
        /// <summary>
        /// 生成设备的 X.509 RSA 客户端证书和 PEM 密钥。
        /// </summary>
        /// <param name="device">已加载租户、客户和设备名称的设备。</param>
        /// <param name="setting">MQTT 内部 CA 配置。</param>
        /// <returns>证书及其 PEM 内容。</returns>
        public static DeviceCertificateIssueResult IssueX509(Device device, MqttBrokerSetting setting)
        {
            if (setting?.CACertificate == null)
            {
                throw new InvalidOperationException("Not found CACertificate");
            }

            if (!Uri.TryCreate(setting.DomainName, UriKind.Absolute, out var uri))
            {
                throw new InvalidOperationException("Please set MqttBroker domain name");
            }

            if (setting.TlsPort <= 0 || setting.TlsPort >= 65535)
            {
                throw new InvalidOperationException("Please set valid MqttBroker TlsPort");
            }

            var altNames = new SubjectAlternativeNameBuilder();
            altNames.AddUserPrincipalName(device.Id.ToString());
            altNames.AddDnsName(uri.Host);
            altNames.AddUri(new Uri($"mqtt://{uri.Host}:{setting.TlsPort}"));
            var customer = device.Customer?.Name ?? "IoTSharp";
            var tenant = device.Tenant?.Name ?? "IoTSharp";
            var name = $"CN={device.Name},C=CN,L={device.Customer?.Province ?? "IoTSharp"},ST={device.Customer?.City ?? "IoTSharp"},O={customer},OU={tenant}";
            var certificate = setting.CACertificate.CreateTlsClientRSA(name, altNames);
            certificate.SavePem(out var publicKey, out var privateKey);
            return new DeviceCertificateIssueResult(certificate, publicKey, privateKey);
        }

        /// <summary>
        /// 使用平台 SM2 根证书签发设备客户端证书。
        /// </summary>
        /// <param name="device">已加载租户、客户和设备名称的设备。</param>
        /// <param name="setting">MQTT 内部证书配置。</param>
        /// <returns>SM2 证书及其 PEM 内容。</returns>
        public static DeviceCertificateIssueResult IssueSm2(Device device, MqttBrokerSetting setting)
        {
            if (setting?.EnableSm2Certificates != true)
            {
                throw new InvalidOperationException("SM2 certificate profile is disabled.");
            }

            var authority = Sm2CertificateFactory.TryLoadAuthority(setting.Sm2CACertificateFile, setting.Sm2CAPrivateKeyFile)
                ?? throw new InvalidOperationException("SM2 certificate authority is not initialized.");
            var customer = device.Customer?.Name ?? "IoTSharp";
            var tenant = device.Tenant?.Name ?? "IoTSharp";
            var subject = $"CN={device.Name},C=CN,O={customer},OU={tenant},SERIALNUMBER={device.Id:N}";
            using var authorityCertificate = authority.Certificate;
            var issued = Sm2CertificateFactory.CreateClient(authority, subject, authorityCertificate.NotAfter);
            return new DeviceCertificateIssueResult(issued.Certificate, issued.PublicKey, issued.PrivateKey);
        }
    }

    /// <summary>
    /// 设备证书签发结果。
    /// </summary>
    public sealed record DeviceCertificateIssueResult(X509Certificate2 Certificate, string PublicKey, string PrivateKey);
}
