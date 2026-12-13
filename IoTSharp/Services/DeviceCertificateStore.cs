using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace IoTSharp.Services
{
    /// <summary>
    /// 设备证书的持久化载荷。字段保持字符串形式，以兼容历史版本只保存 PrivateKey 和 PublicKey 的 JSON。
    /// </summary>
    public sealed class DeviceCertificateEnvelope
    {
        public string PrivateKey { get; set; }
        public string PublicKey { get; set; }
        public string CertificateProfile { get; set; } = "x509-rsa";
        public string IssuedAtUtc { get; set; }
        public string NotAfterUtc { get; set; }
        public string SerialNumber { get; set; }
        public string RevokedAtUtc { get; set; }
        public string RevocationReason { get; set; }
    }

    /// <summary>
    /// 读取和更新设备证书载荷，兼容旧版字段大小写和旧版 JSON 结构。
    /// </summary>
    public static class DeviceCertificateStore
    {
        /// <summary>
        /// 尝试从身份载荷中读取证书信息。
        /// </summary>
        /// <param name="json">身份载荷。</param>
        /// <param name="envelope">解析后的证书信息。</param>
        /// <returns>载荷包含证书公钥和私钥时返回 true。</returns>
        public static bool TryRead(string json, out DeviceCertificateEnvelope envelope)
        {
            envelope = null;
            Dictionary<string, string> values;
            try
            {
                values = JsonObjectSerializer.Deserialize<Dictionary<string, string>>(json);
            }
            catch (JsonException)
            {
                return false;
            }
            if (values == null)
            {
                return false;
            }

            var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in values)
            {
                if (!normalized.TryAdd(item.Key, item.Value))
                {
                    return false;
                }
            }
            if (!normalized.TryGetValue("PrivateKey", out var privateKey)
                || !normalized.TryGetValue("PublicKey", out var publicKey)
                || string.IsNullOrWhiteSpace(privateKey)
                || string.IsNullOrWhiteSpace(publicKey))
            {
                return false;
            }

            normalized.TryGetValue("CertificateProfile", out var profile);
            normalized.TryGetValue("IssuedAtUtc", out var issuedAt);
            normalized.TryGetValue("NotAfterUtc", out var notAfter);
            normalized.TryGetValue("SerialNumber", out var serialNumber);
            normalized.TryGetValue("RevokedAtUtc", out var revokedAt);
            normalized.TryGetValue("RevocationReason", out var revocationReason);
            envelope = new DeviceCertificateEnvelope
            {
                PrivateKey = privateKey,
                PublicKey = publicKey,
                CertificateProfile = string.IsNullOrWhiteSpace(profile) ? "x509-rsa" : profile,
                IssuedAtUtc = issuedAt,
                NotAfterUtc = notAfter,
                SerialNumber = serialNumber,
                RevokedAtUtc = revokedAt,
                RevocationReason = revocationReason
            };
            return true;
        }

        /// <summary>
        /// 将证书信息写回设备身份载荷。
        /// </summary>
        /// <param name="envelope">证书信息。</param>
        /// <returns>兼容历史身份字段的 JSON。</returns>
        public static string Serialize(DeviceCertificateEnvelope envelope)
        {
            return JsonObjectSerializer.Serialize(envelope);
        }

        /// <summary>将新签发的证书、指纹和公开生命周期信息应用到设备身份。</summary>
        public static void SetIssuedCertificate(DeviceIdentity identity, DeviceCertificateIssueResult issued, string profile)
        {
            identity.IdentityType = IdentityType.X509Certificate;
            identity.IdentityId = issued.Certificate.Thumbprint;
            identity.IdentityValue = Serialize(new DeviceCertificateEnvelope
            {
                PrivateKey = issued.PrivateKey,
                PublicKey = issued.PublicKey,
                CertificateProfile = profile,
                IssuedAtUtc = issued.Certificate.NotBefore.ToUniversalTime().ToString("O"),
                NotAfterUtc = issued.Certificate.NotAfter.ToUniversalTime().ToString("O"),
                SerialNumber = issued.Certificate.SerialNumber
            });
        }

        /// <summary>
        /// 判断证书是否已经吊销。
        /// </summary>
        /// <param name="envelope">证书信息。</param>
        /// <returns>已记录吊销时间时返回 true。</returns>
        public static bool IsRevoked(DeviceCertificateEnvelope envelope) =>
            envelope != null && !string.IsNullOrWhiteSpace(envelope.RevokedAtUtc);
    }
}
