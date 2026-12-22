namespace IoTSharp.EventBus.SonnetMQ;

public sealed class SonnetMqEventBusOptions
{
    internal SonnetMqSubscriptionHealth Health { get; set; } = new();
    internal SonnetMqQueueMonitor QueueMonitor { get; } = new();
    internal volatile bool RetiredLayoutChanged;

    /// <summary>积压且位点停止推进的告警阈值，秒。零关闭告警。</summary>
    public int QueueStallWarningSeconds { get; set; } = 120;

    /// <summary>扩展诊断时长，最多 720 小时。零沿用启动诊断秒数。</summary>
    public int ContinuousDiagnosticsHours { get; set; }

    /// <summary>遥测与属性各自的独立主题数。默认单主题，改变布局前须排空旧组并完成预检。</summary>
    public int DataPartitions { get; set; } = 1;

    /// <summary>切换或回退时检查指定旧布局的所有原组均已追平。默认从单主题切换。</summary>
    public int PreviousDataPartitions { get; set; } = 1;

    /// <summary>仅对服务端声明能力且整批均无需规则的原生收件箱启用合并确认。</summary>
    public bool CombineNoRulesAck { get; set; }

    /// <summary>主遥测每次拉取的最大条数。零沿用全局设置，远程服务端最多返回 1000 条。</summary>
    public int TelemetryPullBatchSize { get; set; }

    /// <summary>每次合并保存的无规则属性消息上限，0 或 1 保持逐条处理，最多 16 条。</summary>
    public int AttributeWriteBatchSize { get; set; }

    /// <summary>维护启动时暂停主遥测及恢复订阅，保留队列和消费位点。不能与启动对账同时使用。</summary>
    public bool PauseTelemetryConsumption { get; set; }

    /// <summary>仅在维护暂停时预览主队列已登记消费组的下一位点。只核验，不产生 ACK。</summary>
    public long? TelemetryPreviewOffset { get; set; }

    /// <summary>暂停预览的连续消息数，须与预览起点配套，最多 1000 条。</summary>
    public int TelemetryPreviewCount { get; set; }

    /// <summary>仅供已审核的主遥测未确认区间使用，起点包含在内。默认不启用。</summary>
    public long? TelemetryReconcileStartOffset { get; set; }

    /// <summary>需逐条核实已落盘且无规则的消息数。最多 1000 条。</summary>
    public int TelemetryReconcileCount { get; set; }

    public string ConnectionString { get; set; } = string.Empty;

    public string ConsumerGroup { get; set; } = "iotsharp";

    public int PullBatchSize { get; set; } = 256;

    /// <summary>遥测单次解码的载荷字节预算。零沿用条数限制，超大单条独立处理。</summary>
    public int TelemetryBatchMaxBytes { get; set; }

    public int IdleDelayMilliseconds { get; set; } = 100;

    public int ActiveCoalesceDefaultSeconds { get; set; } = 300;

    public int ActiveTimeoutCacheSeconds { get; set; } = 300;

    public int MaxDeliveryAttempts { get; set; } = 3;

    /// <summary>启动后记录分段处理耗时的时长，单位为秒。零表示关闭。</summary>
    public int ProcessingDiagnosticsSeconds { get; set; }

    public string DeadLetterTopicSuffix { get; set; } = ".errors";

    public int DeadLetterStackTraceMaxChars { get; set; } = 8192;
}
