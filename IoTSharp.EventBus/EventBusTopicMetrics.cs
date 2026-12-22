namespace IoTSharp.EventBus;

/// <summary>固定订阅或独立分区的一次统计。不可核验的数值保持 null，不包含设备、租户、消费组和连接信息。</summary>
public sealed class EventBusTopicMetrics
{
    /// <summary>平台定义的消息类型。</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>该类型的分区后缀。未分区的订阅为空。</summary>
    public string Partition { get; init; } = string.Empty;

    /// <summary>取得该主题统计的时间，缓存命中时保持原值。</summary>
    public DateTimeOffset SampledAtUtc { get; init; }

    /// <summary>下一生产位点。</summary>
    public long? PublishedTotal { get; init; }

    /// <summary>配置组有效的下一消费位点。</summary>
    public long? AcknowledgedTotal { get; init; }

    /// <summary>生产与消费位点的差。</summary>
    public long? PendingTotal { get; init; }

    /// <summary>相邻有效采样的实际间隔，单位为秒。</summary>
    public double? WindowSeconds { get; init; }

    /// <summary>生产位点的每秒增量。</summary>
    public double? IncomingMessagesPerSecond { get; init; }

    /// <summary>消费位点的每秒增量，不代表外部动作完成量。</summary>
    public double? AcknowledgedMessagesPerSecond { get; init; }

    /// <summary>每秒净消化量，负值表示积压增长。</summary>
    public double? NetDrainPerSecond { get; init; }

    /// <summary>实际拉取到且与本次位点一致的队首消息年龄，单位为秒。队列已空或未观察到时为 null。</summary>
    public double? OldestMessageAgeSeconds { get; init; }

    /// <summary>持续观察到存在积压且消费位点未前进的秒数，维护暂停时不计。</summary>
    public double? NoProgressSeconds { get; init; }

    /// <summary>达到停滞告警阈值。无法判断、已暂停或关闭告警时为 null。</summary>
    public bool? Stalled { get; init; }
}
