using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using IoTSharp.Data;
using IoTSharp.Storage;
using Microsoft.Extensions.Logging;
using SonnetDB.Data.Mq;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>在限时诊断窗口中汇总 SonnetMQ 分段耗时、实际消费进度和停滞告警。</summary>
internal static class SonnetMqProcessingLog
{
    private const int WindowSeconds = 30;
    private const int MaxSeconds = 1800;

    /// <summary>扩展诊断有独立时长上限，不改变既有启动诊断的范围。</summary>
    internal static int DurationSeconds(SonnetMqEventBusOptions options)
        => options.ContinuousDiagnosticsHours > 0
            ? Math.Min(options.ContinuousDiagnosticsHours, 720) * 3600
            : Math.Clamp(options.ProcessingDiagnosticsSeconds, 0, MaxSeconds);

    /// <summary>只在开启诊断时监听处理指标和采样队列，不启动独立的常驻轮询。</summary>
    internal static async Task RunAsync(ILogger logger, SonnetMqEventBusOptions options,
        SndbMqClient client, CancellationToken stoppingToken, SonnetDbWriteWindow? writes = null)
    {
        // 日志任务比工作器先退出时立即关闭采样，正在消费的订阅随后不再创建诊断集合。
        using var activeWrites = writes;
        int duration = DurationSeconds(options);
        bool detailed = logger.IsEnabled(LogLevel.Information);
        if (duration == 0 || !detailed && (!logger.IsEnabled(LogLevel.Warning) || options.QueueStallWarningSeconds <= 0))
        {
            return;
        }

        var stages = new ConcurrentDictionary<string, StageWindow>(StringComparer.Ordinal);
        var counts = new ConcurrentDictionary<(string Kind, string Outcome), DeliveryCount>();
        var rejections = new ConcurrentDictionary<(string Kind, string Reason), DeliveryCount>();
        var prechecks = new ConcurrentDictionary<(string Mode, string Reason), DeliveryCount>();
        var fields = new ConcurrentDictionary<(string Name, string Outcome), DeliveryCount>();
        var lookupRetries = new DeliveryCount();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == SonnetMqProcessingMetrics.MeterName && instrument is Histogram<double>)
            {
                source.EnableMeasurementEvents(instrument, stages.GetOrAdd(instrument.Name, static _ => new StageWindow()));
            }
            else if (instrument.Meter.Name == SonnetMqProcessingMetrics.MeterName
                     && instrument.Name is "delivery.messages" or "rules.lookup.retries" or "rules.precheck.messages" or "telemetry.dead_letters"
                         or "telemetry.points" or "telemetry.fields" or "attribute.fields" or "attribute.watermark.fields"
                         or "attribute.cache"
                         or "attribute.watermark.batches")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            if (instrument.Name == "rules.lookup.retries")
                lookupRetries.Add(count);
            else if (instrument.Name == "attribute.cache" && tags.Length == 1 && tags[0].Key == "kind"
                && tags[0].Value is string kindName && kindName is "hit" or "miss" or "written")
                fields.GetOrAdd((instrument.Name, kindName), static _ => new DeliveryCount()).Add(count);
            else if (instrument.Name is "telemetry.fields" or "attribute.watermark.fields" && tags.Length == 0)
                fields.GetOrAdd((instrument.Name, "total"), static _ => new DeliveryCount()).Add(count);
            else if (instrument.Name == "attribute.watermark.batches" && tags.Length == 1
                && tags[0].Key == "outcome" && tags[0].Value is string batch
                && batch is "committed" or "conflict" or "fallback" or "bypass")
                fields.GetOrAdd((instrument.Name, batch), static _ => new DeliveryCount()).Add(count);
            else if (instrument.Name is "telemetry.points" or "attribute.fields" && tags.Length == 1
                && tags[0].Key == "outcome" && tags[0].Value is string result
                && result is "confirmed" or "unknown" or "failed" or "changed" or "unchanged" or "older" or "inserted")
                fields.GetOrAdd((instrument.Name, result), static _ => new DeliveryCount()).Add(count);
            else if (instrument.Name == "telemetry.dead_letters" && tags.Length == 2
                && tags[0].Value is string topic && tags[1].Value is string category)
                rejections.GetOrAdd((topic, category), static _ => new DeliveryCount()).Add(count);
            else if (instrument.Name == "rules.precheck.messages" && tags.Length == 2
                && tags[0].Value is string mode && tags[1].Value is string reason)
                prechecks.GetOrAdd((mode, reason), static _ => new DeliveryCount()).Add(count);
            else if (tags.Length == 2 && tags[0].Value is string kind && tags[1].Value is string outcome)
                counts.GetOrAdd((kind, outcome), static _ => new DeliveryCount()).Add(count);
        });
        listener.SetMeasurementEventCallback<double>(static (_, milliseconds, _, state) =>
        {
            ((StageWindow)state!).Record(milliseconds);
        });
        if (detailed)
            listener.Start();
        using var efDiagnostics = detailed ? new SonnetMqAttributeEfDiagnostics() : null;

        var subscriptions = SonnetMqEventBusTopics.GetSubscriptions(options)
            .Where(s => s.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery or SonnetMqEventKinds.AttributeData)
            .ToArray();
        var first = 0;
        var started = Stopwatch.GetTimestamp();
        try
        {
            for (var elapsed = 0; elapsed < duration; elapsed += WindowSeconds)
            {
                var window = Math.Min(WindowSeconds, duration - elapsed);
                var remaining = TimeSpan.FromSeconds(duration) - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    break;
                var interval = TimeSpan.FromSeconds(window);
                if (remaining < interval)
                    interval = remaining;
                // 采样与原有窗口等待并行，避免把统计查询耗时叠加到正常完成率的分母上。
                var samples = SampleQueuesAsync(logger, client, options, subscriptions, first, interval, stoppingToken);
                await Task.WhenAll(Task.Delay(interval, stoppingToken), samples);
                first = await samples;
                activeWrites?.Flush(logger, window);
                var retries = lookupRetries.Take();
                if (retries > 0)
                    logger.LogWarning("SonnetMQ 规则只读查询在 {WindowSeconds} 秒内退避 {Retries} 次。", window, retries);
                foreach (var (key, values) in prechecks)
                {
                    long count = values.Take();
                    if (count > 0)
                        logger.LogInformation(
                            "SonnetMQ rule precheck {Mode} {Reason} over {WindowSeconds}s. Messages={Messages}",
                            key.Mode, key.Reason, window, count);
                }
                foreach (var (key, values) in rejections)
                {
                    long count = values.Take();
                    if (count > 0)
                        logger.LogWarning("SonnetMQ isolated {Kind} {Reason} over {WindowSeconds}s. Messages={Messages}",
                            key.Kind, key.Reason, window, count);
                }
                foreach (var (key, values) in counts)
                {
                    long count = values.Take();
                    if (count > 0)
                        logger.LogInformation(
                            "SonnetMQ delivery {Kind} {Outcome} over {WindowSeconds}s. Messages={Messages} Rate={Rate:F2}/s",
                            key.Kind, key.Outcome, window, count, (double)count / window);
                }
                foreach (var (key, values) in fields)
                {
                    long count = values.Take();
                    if (count > 0)
                        logger.LogInformation(
                            "SonnetMQ quantity {Name} {Outcome} over {WindowSeconds}s. Count={Count} Rate={Rate:F2}/s",
                            key.Name, key.Outcome, window, count, (double)count / window);
                }
                foreach (var (stage, values) in stages)
                {
                    if (values.TakeSnapshot() is { } sample)
                    {
                        logger.LogInformation(
                            "SonnetMQ processing stage {Stage} over {WindowSeconds}s. Samples={Samples} TotalMs={TotalMs:F2} MeanMs={MeanMs:F2} P50UpperMs={P50UpperMs:F2} P95UpperMs={P95UpperMs:F2} P99UpperMs={P99UpperMs:F2} MaxMs={MaxMs:F2}",
                            stage, window, sample.Count, sample.Total, sample.Total / sample.Count, sample.P50Upper, sample.P95Upper, sample.P99Upper, sample.Max);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>每次查询最多一秒，整轮最多三秒。超时后下轮从未采到的分区继续，避免慢分区饥饿。</summary>
    private static async Task<int> SampleQueuesAsync(ILogger logger, SndbMqClient client, SonnetMqEventBusOptions options,
        SonnetMqSubscription[] subscriptions, int first, TimeSpan interval, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(interval < TimeSpan.FromSeconds(3) ? interval : TimeSpan.FromSeconds(3));
        await Task.Yield();
        for (int i = 0; i < subscriptions.Length; i++)
        {
            int index = (first + i) % subscriptions.Length;
            if (deadline.IsCancellationRequested)
                return index;
            var subscription = subscriptions[index];
            using var query = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            query.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                var stats = await client.GetStatsAsync(subscription.Topic, query.Token).WaitAsync(query.Token);
                bool found = stats.ConsumerOffsets.TryGetValue(options.ConsumerGroup, out long consumer);
                long next = stats.NextOffset, retained = stats.MessageCount;
                var sample = options.QueueMonitor.Observe(subscription, next, retained, found ? consumer : null,
                    DateTimeOffset.UtcNow, options, diagnostics: true, out bool warn);
                logger.LogInformation(
                    "SonnetMQ queue {Kind} AtUtc={SampledAt:O} Next={Next} Consumer={Consumer} Retained={Retained} Lag={Lag} Partition={Partition} WindowSeconds={Seconds} IncomingPerSecond={In} AcknowledgedPerSecond={Ack} NetDrainPerSecond={Drain} OldestAgeSeconds={Age} NoProgressSeconds={Idle}",
                    subscription.Kind, sample.SampledAtUtc, next, found ? (object)consumer : "UNKNOWN",
                    retained, (object?)sample.PendingTotal ?? "UNKNOWN", sample.Partition, Number(sample.WindowSeconds),
                    Number(sample.IncomingMessagesPerSecond), Number(sample.AcknowledgedMessagesPerSecond),
                    Number(sample.NetDrainPerSecond), Number(sample.OldestMessageAgeSeconds), Number(sample.NoProgressSeconds));
                if (warn)
                    logger.LogWarning("SonnetMQ 消费停滞。Kind={Kind} Partition={Partition} Consumer={Consumer} Lag={Lag} NoProgressSeconds={Seconds}",
                        sample.Kind, sample.Partition, consumer, sample.PendingTotal, sample.NoProgressSeconds);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                // 错误可能携带服务端地址、凭据或组名，仅输出固定事件类型及采样时间。
                options.QueueMonitor.Invalidate(subscription.Topic, diagnostics: true);
                logger.LogInformation(
                    "SonnetMQ queue {Kind} AtUtc={SampledAt:O} Next=UNKNOWN Consumer=UNKNOWN Retained=UNKNOWN Lag=UNKNOWN Partition={Partition}",
                    subscription.Kind, DateTimeOffset.UtcNow, SonnetMqQueueMonitor.Partition(subscription));
            }
        }
        return 0;

        static object Number(double? value) => value.HasValue ? Math.Round(value.Value, 3) : "UNKNOWN";
    }

    private sealed class DeliveryCount
    {
        private long _count;
        internal void Add(long value) => Interlocked.Add(ref _count, value);
        internal long Take() => Interlocked.Exchange(ref _count, 0);
    }

    private sealed class StageWindow
    {
        private static readonly double[] Bounds = [0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000, 10000];
        private readonly Lock _lock = new();
        private readonly long[] _bins = new long[Bounds.Length + 1];
        private long _count;
        private double _total;
        private double _max;

        internal void Record(double milliseconds)
        {
            var position = Array.BinarySearch(Bounds, milliseconds);
            lock (_lock)
            {
                _bins[position >= 0 ? position : ~position]++;
                _count++;
                _total += milliseconds;
                _max = Math.Max(_max, milliseconds);
            }
        }

        internal StageSnapshot? TakeSnapshot()
        {
            lock (_lock)
            {
                if (_count == 0)
                {
                    return null;
                }

                var snapshot = new StageSnapshot(_count, _total, BucketUpper(0.5), BucketUpper(0.95), BucketUpper(0.99), _max);
                _count = 0;
                _total = 0;
                _max = 0;
                Array.Clear(_bins);
                return snapshot;
            }
        }

        private double BucketUpper(double quantile)
        {
            var rank = (long)Math.Ceiling(_count * quantile);
            for (var index = 0; index < Bounds.Length; index++)
            {
                rank -= _bins[index];
                if (rank <= 0)
                {
                    return Math.Min(Bounds[index], _max);
                }
            }

            return _max;
        }
    }

    private readonly record struct StageSnapshot(long Count, double Total, double P50Upper, double P95Upper, double P99Upper, double Max);
}
