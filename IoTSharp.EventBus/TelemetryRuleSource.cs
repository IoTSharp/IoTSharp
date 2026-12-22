using IoTSharp.Contracts;
using System.Security.Cryptography;
using System.Text;

namespace IoTSharp.EventBus;

/// <summary>逐点回执确认的原始消息身份。随调用显式传递，不写入设备上报的业务数据。</summary>
internal sealed record TelemetryRuleSource(Guid TenantId, Guid DeviceId, string IngestionKey)
{
    /// <summary>同一原消息的同类规则在重投、重启和恢复主题下保持同一业务标识。</summary>
    internal string BusinessId(Guid ruleId, EventType kind)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(TenantId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(DeviceId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(ruleId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(IngestionKey);
        if (kind is not (EventType.Telemetry or EventType.TelemetryArray))
            throw new ArgumentOutOfRangeException(nameof(kind));

        // 可变长度的来源键放在末尾，身份不随规则当前版本、执行时间或批次划分变化。
        var identity = FormattableString.Invariant($"iotsharp.telemetry.rule.v1/{TenantId:N}/{DeviceId:N}/{ruleId:N}/{(int)kind}/{IngestionKey}");
        return "tr1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    /// <summary>同一规则的不同节点和同一节点在循环中的多次调用各自有独立标识。</summary>
    internal static string ActionId(string businessId, Guid nodeId, int occurrence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(businessId);
        ArgumentOutOfRangeException.ThrowIfEqual(nodeId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        return FormattableString.Invariant($"{businessId}/{nodeId:N}/{occurrence}");
    }
}
