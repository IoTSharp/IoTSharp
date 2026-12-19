using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using IoTSharp.Data;
using IoTSharp.Storage;
using Microsoft.Extensions.Logging;
using SonnetDB.Data.Mq;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>在启动后的有界时间内，将 SonnetMQ 分段耗时汇总到应用日志。</summary>
internal static class SonnetMqProcessingLog
{
    private const int WindowSeconds = 30;
    private const int MaxSeconds = 1800;

    /// <summary>只在开启诊断时监听处理指标和采样队列，不启动独立的常驻轮询。</summary>
    internal static async Task RunAsync(ILogger logger, SonnetMqEventBusOptions options,
        SndbMqClient client, CancellationToken stoppingToken, SonnetDbWriteWindow? writes = null)
    {
        // 日志任务比工作器先退出时立即关闭采样，正在消费的订阅随后不再创建诊断集合。
        using var activeWrites = writes;
        int seconds = options.ProcessingDiagnosticsSeconds;
        if (seconds <= 0 || !logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var stages = new ConcurrentDictionary<string, StageWindow>(StringComparer.Ordinal);
        var counts = new ConcurrentDictionary<(string Kind, string Outcome), DeliveryCount>();
        var rejections = new ConcurrentDictionary<(string Kind, string Reason), DeliveryCount>();
        var prechecks = new ConcurrentDictionary<(string Mode, string Reason), DeliveryCount>();
        var lookupRetries = new DeliveryCount();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == SonnetMqProcessingMetrics.MeterName && instrument is Histogram<double>)
            {
                source.EnableMeasurementEvents(instrument, stages.GetOrAdd(instrument.Name, static _ => new StageWindow()));
            }
            else if (instrument.Meter.Name == SonnetMqProcessingMetrics.MeterName
                     && instrument.Name is "delivery.messages" or "rules.lookup.retries" or "rules.precheck.messages" or "telemetry.dead_letters")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            if (instrument.Name == "rules.lookup.retries")
                lookupRetries.Add(count);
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
        listener.Start();
        using var efDiagnostics = new SonnetMqAttributeEfDiagnostics();

        var duration = Math.Min(seconds, MaxSeconds);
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
                await Task.WhenAll(Task.Delay(interval, stoppingToken),
                    SampleQueuesAsync(logger, client, options.ConsumerGroup, interval, stoppingToken));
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
                foreach (var (stage, values) in stages)
                {
                    if (values.TakeSnapshot() is { } sample)
                    {
                        logger.LogInformation(
                            "SonnetMQ processing stage {Stage} over {WindowSeconds}s. Samples={Samples} TotalMs={TotalMs:F2} MeanMs={MeanMs:F2} P50UpperMs={P50UpperMs:F2} P95UpperMs={P95UpperMs:F2} MaxMs={MaxMs:F2}",
                            stage, window, sample.Count, sample.Total, sample.Total / sample.Count, sample.P50Upper, sample.P95Upper, sample.Max);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>每窗口起点只读三个主题，每次最多一秒。统计失败只记录未知，不能改变订阅进度。</summary>
    private static async Task SampleQueuesAsync(ILogger logger, SndbMqClient client, string group,
        TimeSpan interval, CancellationToken stoppingToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(interval < TimeSpan.FromSeconds(3) ? interval : TimeSpan.FromSeconds(3));
        await Task.Yield();
        foreach (var subscription in SonnetMqEventBusTopics.Subscriptions)
        {
            if (subscription.Kind is not (SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery
                or SonnetMqEventKinds.AttributeData))
                continue;
            if (deadline.IsCancellationRequested)
                return;
            using var query = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            query.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                var stats = await client.GetStatsAsync(subscription.Topic, query.Token).WaitAsync(query.Token);
                bool found = stats.ConsumerOffsets.TryGetValue(group, out long consumer);
                long next = stats.NextOffset, retained = stats.MessageCount;
                bool valid = found && retained >= 0 && retained <= next && consumer >= next - retained && consumer <= next;
                logger.LogInformation(
                    "SonnetMQ queue {Kind} AtUtc={SampledAt:O} Next={Next} Consumer={Consumer} Retained={Retained} Lag={Lag}",
                    subscription.Kind, DateTimeOffset.UtcNow, next, found ? (object)consumer : "UNKNOWN",
                    retained, valid ? (object)(next - consumer) : "UNKNOWN");
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                // 错误可能携带服务端地址、凭据或组名，仅输出固定事件类型及采样时间。
                logger.LogInformation(
                    "SonnetMQ queue {Kind} AtUtc={SampledAt:O} Next=UNKNOWN Consumer=UNKNOWN Retained=UNKNOWN Lag=UNKNOWN",
                    subscription.Kind, DateTimeOffset.UtcNow);
            }
        }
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

                var snapshot = new StageSnapshot(_count, _total, BucketUpper(0.5), BucketUpper(0.95), _max);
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

    private readonly record struct StageSnapshot(long Count, double Total, double P50Upper, double P95Upper, double Max);
}
