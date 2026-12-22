using System.Collections.Concurrent;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>
/// 随配置实例共享的消费组观察器。仅保留固定订阅的最近队首和位点。
/// 接口与处理日志独立计算速率，刷新仪表盘不会清空告警窗口。
/// </summary>
internal sealed class SonnetMqQueueMonitor
{
    private readonly ConcurrentDictionary<string, Head> _heads = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Topic, bool Diagnostics), Position> _last = [];
    private readonly Lock _gate = new();

    private readonly record struct Head(long Offset, DateTimeOffset Timestamp);
    private readonly record struct Position(long Published, long Acknowledged, DateTimeOffset At,
        DateTimeOffset? PendingSince, bool Stalled);

    /// <summary>只记录正常拉取时观察到的首条元数据，不为诊断发起拉取、注册或确认。</summary>
    internal void RecordHead(string topic, long offset, DateTimeOffset timestamp)
        => _heads[topic] = new Head(offset, timestamp);

    /// <summary>未知采样隔断连续观察，后续有效样本重新建立基线。</summary>
    internal void Invalidate(string topic, bool diagnostics)
    {
        lock (_gate)
            _last.Remove((topic, diagnostics));
    }

    /// <summary>根据配置组的下一位点计算变化量。裁剪、重置或时间倒退时不外推速率。</summary>
    internal EventBusTopicMetrics Observe(SonnetMqSubscription subscription, long next, long retained,
        long? consumer, DateTimeOffset at, SonnetMqEventBusOptions options, bool diagnostics, out bool warn)
    {
        var key = (subscription.Topic, diagnostics);
        bool rangeValid = retained >= 0 && retained <= next;
        bool valid = rangeValid && consumer >= next - retained && consumer <= next;
        bool paused = options.PauseTelemetryConsumption &&
            subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery;
        long? lag = valid ? next - consumer : null;
        double? incoming = null, acknowledged = null, elapsed = null, age = null, idle = null;
        bool? stalled = null;
        warn = false;
        if (lag > 0 && _heads.TryGetValue(subscription.Topic, out var head) && head.Offset == consumer &&
            head.Timestamp != default && head.Timestamp <= at)
            age = (at - head.Timestamp).TotalSeconds;

        lock (_gate)
        {
            if (!valid)
                _last.Remove(key);
            else
            {
                long offset = consumer!.Value;
                DateTimeOffset? since = !paused && lag > 0 ? at : null;
                bool wasStalled = false;
                if (_last.TryGetValue(key, out var previous) && previous.At < at
                    && previous.Published <= next && previous.Acknowledged <= offset)
                {
                    elapsed = (at - previous.At).TotalSeconds;
                    incoming = (next - previous.Published) / elapsed;
                    acknowledged = (offset - previous.Acknowledged) / elapsed;
                    // 仪表盘长时间无人访问时，两个孤立样本不构成持续停滞证据。
                    if (since.HasValue && offset == previous.Acknowledged && elapsed <= 180)
                    {
                        since = previous.PendingSince ?? at;
                        wasStalled = previous.Stalled;
                    }
                }
                if (!paused)
                {
                    idle = since.HasValue ? (at - since.Value).TotalSeconds : 0;
                    if (options.QueueStallWarningSeconds > 0)
                        stalled = idle >= options.QueueStallWarningSeconds;
                }
                warn = stalled == true && !wasStalled;
                _last[key] = new Position(next, offset, at, since, stalled == true);
            }
        }

        return new EventBusTopicMetrics
        {
            Kind = subscription.Kind,
            Partition = Partition(subscription),
            SampledAtUtc = at,
            PublishedTotal = rangeValid ? next : null,
            AcknowledgedTotal = valid ? consumer : null,
            PendingTotal = lag,
            WindowSeconds = elapsed,
            IncomingMessagesPerSecond = incoming,
            AcknowledgedMessagesPerSecond = acknowledged,
            NetDrainPerSecond = acknowledged - incoming,
            NoProgressSeconds = idle,
            Stalled = stalled,
            OldestMessageAgeSeconds = age
        };
    }

    /// <summary>只公开固定消息类型后的分区后缀，不暴露服务端路径或消费组。</summary>
    internal static string Partition(SonnetMqSubscription subscription)
    {
        var basis = SonnetMqEventBusTopics.Subscriptions.FirstOrDefault(s => s.Kind == subscription.Kind);
        return basis != null && subscription.Topic.StartsWith(basis.Topic + ".", StringComparison.Ordinal)
            ? subscription.Topic[(basis.Topic.Length + 1)..] : string.Empty;
    }
}
