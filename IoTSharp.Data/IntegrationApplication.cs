using System;
using System.Text.Json.Serialization;

namespace IoTSharp.Data;

/// <summary>租户或客户授权的第三方应用。Id 作为 OAuth2 的 client_id，不关联平台登录账号。</summary>
public sealed class IntegrationApplication
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }

    /// <summary>空值表示租户级授权。客户级授权必须同时匹配租户和客户。</summary>
    public Guid? CustomerId { get; set; }

    public string Name { get; set; }
    public string Scope { get; set; }

    /// <summary>只保存高熵随机密钥的 SHA-256 摘要，禁止在 API 中返回。</summary>
    [JsonIgnore]
    public string SecretHash { get; set; }

    /// <summary>密钥轮换或禁用时同步更换，用于并发检查和撤销旧令牌。</summary>
    [JsonIgnore]
    public Guid CredentialVersion { get; set; } = Guid.NewGuid();

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? RotatedAtUtc { get; set; }
    public DateTime? DisabledAtUtc { get; set; }
}
