namespace IoTSharp.EventBus.SonnetMQ;

public sealed class SonnetMqEventBusOptions
{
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
