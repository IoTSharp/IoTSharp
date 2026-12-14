namespace IoTSharp.Storage;

/// <summary>
/// 队列批次中可精确定位的字段冲突。仅当此前所有消息已完成存储，且当前及后续消息未写入时抛出。
/// 不包含原始字段值，写入结果未知和暂时性故障仍走恢复流程。
/// </summary>
internal sealed class TelemetryFieldConflictException(
    int messageIndex, Guid deviceId, string fieldName, string reason)
    : InvalidOperationException($"Telemetry field conflict. DeviceId={deviceId}, field={fieldName}, reason={reason}")
{
    /// <summary>从零开始的失败下标，也是已完成存储的前缀长度。</summary>
    internal int MessageIndex { get; } = messageIndex;
    internal Guid DeviceId { get; } = deviceId;
    internal string FieldName { get; } = fieldName;
    internal string Reason { get; } = reason;

    /// <summary>只允许订阅处理器在完成前缀规则后标记，防止仅凭写入结果跨过尚未处理的消息。</summary>
    internal bool PrefixCompleted { get; set; }
}
