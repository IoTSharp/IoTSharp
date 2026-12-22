using System.Globalization;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>生产、消费和独立审计共用的固定主题布局。禁止通过自由路径指定待审核主题。</summary>
internal readonly record struct SonnetMqPartitionLayout(int Count, int Index)
{
    internal const string Telemetry = "iotsharp.services.datastream.telemetrydata";
    internal string TelemetryTopic => Name(Telemetry, Count, Index);

    /// <summary>兼容单主题，启用分区后按唯一设备主键校验消息归属。</summary>
    internal bool MatchesDevice(Guid deviceId) => Count == 1 || Partition(deviceId, Count) == Index;

    /// <summary>固定 Guid 字节顺序和哈希算法，重启或调整租户不改变同一布局内的路由。</summary>
    internal static int Partition(Guid deviceId, int count)
    {
        ValidateCount(count);
        if (deviceId == Guid.Empty)
            throw new InvalidDataException("分区消息必须携带有效设备主键。");
        Span<byte> bytes = stackalloc byte[16];
        deviceId.TryWriteBytes(bytes);
        uint hash = 2166136261;
        foreach (var b in bytes)
            hash = unchecked((hash ^ b) * 16777619);
        // 混合高位，避免设备主键的连续编号只改变固定几个字节时集中到同一分区。
        hash ^= hash >> 16;
        hash = unchecked(hash * 0x7feb352d);
        hash ^= hash >> 15;
        return (int)(hash & (uint)(count - 1));
    }

    /// <summary>路由和审计只允许版本约定的分区数。</summary>
    internal static void ValidateCount(int count)
    {
        if (count is not (1 or 2 or 4 or 8))
            throw new InvalidOperationException("SonnetMQ 数据主题数只支持 1、2、4、8。");
    }

    /// <summary>单主题保留原始名称，分区名称同时编码布局大小和从零开始的下标。</summary>
    internal static string Name(string topic, int count, int index)
    {
        ValidateCount(count);
        if ((uint)index >= (uint)count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return count == 1 ? topic : FormattableString.Invariant($"{topic}.p{count:00}.{index:00}");
    }

    /// <summary>只选择一个明确分区。配置冲突、缺少分区编号或携带旧审批参数时拒绝访问。</summary>
    internal static bool TryReadAudit(Func<string, string?> environment, out SonnetMqPartitionLayout layout)
    {
        layout = default;
        var app = environment("SonnetMQ__DataPartitions");
        var audit = environment("IOTSHARP_AUDIT_DATA_PARTITIONS");
        var selected = environment("IOTSHARP_AUDIT_PARTITION_INDEX");
        if (app != null && audit != null && app != audit
            || !int.TryParse(audit ?? app ?? "1", NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count is not (1 or 2 or 4 or 8))
            return false;
        if (count == 1)
        {
            layout = new(1, 0);
            return selected == null;
        }
        if (!int.TryParse(selected, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= count
            || !string.IsNullOrEmpty(environment("IOTSHARP_NO_RULE_REVIEW"))
            || !string.IsNullOrEmpty(environment("SonnetMQ__TelemetryReconcileStartOffset"))
            || !string.IsNullOrEmpty(environment("SonnetMQ__TelemetryPreviewOffset")))
            return false;
        layout = new(count, index);
        return true;
    }
}
