using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.EventBus;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Data;
using SonnetDB.Data.Mq;
using SonnetDB.EntityFrameworkCore.Extensions;

namespace IoTSharp.Benchmarks.Load;

/// <summary>仅由回环联调入口调用。计时从预热批 ACK 到末批 ACK，包含拉取、解码、存储和真实空规则预查。</summary>
internal static class TelemetryCatchupProbe
{
    internal static async Task<int> RunAsync(string connection, string topic, string mode, CancellationToken token)
    {
        bool prefix = mode == "telemetry-receipt-prefix";
        bool smoke = prefix || mode.EndsWith("-smoke", StringComparison.Ordinal), grouped = mode != "telemetry-ordered";
        bool line = mode.StartsWith("telemetry-line", StringComparison.Ordinal);
        bool receipt = mode.StartsWith("telemetry-receipt", StringComparison.Ordinal);
        bool recovery = mode is "telemetry-receipt-lost" or "telemetry-receipt-resume";
        bool partitioned = mode == "telemetry-partitions-smoke";
        bool paired = mode.Contains("-2p", StringComparison.Ordinal);
        int width = partitioned || mode.StartsWith("telemetry-1", StringComparison.Ordinal) ? 1
            : mode.StartsWith("telemetry-28", StringComparison.Ordinal) ? 28 : 0;
        bool native = width != 0, combine = mode.Contains("-combined", StringComparison.Ordinal);
        bool requestIngest = mode.Contains("-ingest", StringComparison.Ordinal);
        bool expectIngest = requestIngest && !mode.Contains("-fallback", StringComparison.Ordinal);
        bool incremental = mode.Contains("-incremental", StringComparison.Ordinal);
        int signals = native ? width : line || receipt || mode.StartsWith("telemetry-changing", StringComparison.Ordinal) ? (smoke ? 2 : 14) : 0;
        int batch = smoke ? 4 : 640, rounds = smoke ? paired ? 2 : 1 : 24, devices = smoke ? 2 : 124;
        int warmup = prefix ? 0 : 2;
        int total = (rounds + warmup) * batch;
        var settings = new AppSettings
        {
            EventBus = EventBusFramework.SonnetMQ, EventBusMQ = EventBusMQ.SonnetMQ,
            CachingUseIn = CachingUseIn.SonnetDB, CachingUseSonnetDBKeyspace = "cache",
            CachingUseSonnetDBNamespace = "probe", ConsumerThreadCount = 1,
            ConnectionStrings = new Dictionary<string, string>
            {
                ["TelemetryStorage"] = connection + $";AutoCreate=true;RemoteWriteBatchSize=128;RemoteGroupByDevice={grouped}"
            }
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(o => o.UseSonnetDB(config =>
        {
            config.ConnectionString = connection;
            config.Keyspace = settings.CachingUseSonnetDBKeyspace;
            config.Namespace = settings.CachingUseSonnetDBNamespace;
            config.ExpirationScanInterval = TimeSpan.Zero;
        }, "CachingUseIn-SonnetDB"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContext<ApplicationDbContext>(o => o.UseSonnetDB(connection));
        using var lineStorage = line ? new LoopbackLineStorage(settings, connection, topic, signals, token) : null;
        var storage = lineStorage ?? new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        services.AddSingleton<IStorage>(storage);
        Guid[] ids = recovery
            ? [Guid.Parse("465a6474-3125-4170-b0d8-fb34401ed45d"), Guid.Parse("579a97e1-a30c-498f-9a36-2bd960ac5c02")]
            : partitioned
            ? [Guid.Parse("00000003-0000-0000-0000-000000000000"), Guid.Parse("00000001-0000-0000-0000-000000000000")]
            : paired
            ? Enumerable.Range(0, 2).SelectMany(p => Enumerable.Range(1, 512).Select(n => new Guid(n, 0, 0, new byte[8]))
                .Where(id => SonnetMqEventBusTopics.Partition(id, 2) == p).Take(devices / 2)).ToArray()
            : Enumerable.Range(0, devices).Select(_ => Guid.NewGuid()).ToArray();
        if (paired && ids.Length != devices)
            throw new InvalidOperationException("未得到等量分区设备。");
        using var receipts = receipt ? new ReceiptProbe(connection, mode, rounds + warmup, token) : null;
        if (receipts != null)
            services.AddSingleton(sp => receipts.CreateWriter(sp.GetRequiredService<IServiceScopeFactory>()));
        if (native)
            services.AddSingleton(sp => SonnetDbReceiptWriter.Create(storage, sp.GetRequiredService<IServiceScopeFactory>(),
                null, 1, 1, multiMeasurement: true, inboxConnection: connection, enableIngest: requestIngest));
        var health = services.AddHealthChecks();
        services.AddEventBus(o =>
        {
            o.AppSettings = settings;
            o.EventBusMQ = connection;
            o.HealthChecks = health;
            o.RunRules = (_, _, _) => throw new InvalidOperationException("合成空规则预查未能确认。");
            o.UseSonnetMQ();
        });
        services.Configure<SonnetMqEventBusOptions>(o =>
        {
            o.TelemetryPullBatchSize = batch;
            o.CombineNoRulesAck = combine;
            o.DataPartitions = partitioned || paired ? 2 : 1;
        });
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        if (native || receipts != null && mode != "telemetry-receipt-resume")
        {
            var owner = new Tenant { Id = receipts?.TenantId ?? Guid.NewGuid(), Name = "receipt-probe" };
            db.Tenant.Add(owner);
            db.Device.AddRange(ids.Select(id => new Device { Id = id, Name = $"device-{id:N}", TenantId = owner.Id }));
            await db.SaveChangesAsync(token);
        }
        var start = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
        if (recovery)
            return await receipts.VerifyRecoveryAsync(scope.ServiceProvider, storage, topic, ids, start, token);
        var rules = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null,
            provider.GetRequiredService<IEasyCachingProviderFactory>());
        provider.GetRequiredService<EventBusOption>().HasNoTelemetryRulesAsync = async messages =>
            (await rules.SelectTelemetryRuleMessagesAsync(messages)).Messages.Count == 0;
        var mq = provider.GetRequiredService<SndbMqClient>();
        if (signals > 0)
        {
            // 各单字段负载预先登记完全相同的列。计时和回读均排除这批建模点。
            var seed = ids.Select(id => new PlayloadData
            {
                DeviceId = id, ts = start.AddSeconds(-1), IngestionKey = "seed",
                MsgBody = Enumerable.Range(0, signals).ToDictionary(i => $"signal{i}", _ => (object)0.5)
            }).ToArray();
            var setup = await storage.StoreTelemetryBatchAsync(seed).WaitAsync(token);
            if (!setup.IsComplete || setup.WrittenRows != devices)
                throw new InvalidOperationException("交替字段预热失败。");
        }
        if (await mq.EnsureConsumerGroupAsync(topic, "iotsharp", token) != 0)
            throw new InvalidOperationException("合成队列必须从零开始。");
        if (native)
            await CheckInboxAsync(connection, topic, 0, token, incremental && !paired);
        if (paired || partitioned)
            await PreparePartitionsAsync(provider, connection, mq, incremental, token);
        if (paired)
            return await MeasurePartitionsAsync(provider, connection, mq, ids, start, width, batch, rounds, mode, token);
        if (partitioned)
            return await VerifyPartitionIsolationAsync(provider, connection, mq, ids, start, token);
        for (int first = 0; first < total; first += batch)
        {
            token.ThrowIfCancellationRequested();
            var entries = new SndbMqPublishEntry[batch];
            for (int i = 0; i < batch; i++)
            {
                int index = first + i;
                entries[i] = new(JsonSerializer.SerializeToUtf8Bytes(new PlayloadData
                {
                    DeviceId = ids[index % devices], ts = start.AddMilliseconds(index),
                    DataCatalog = DataCatalog.TelemetryData, DataSide = DataSide.ClientSide,
                    MsgBody = native
                        ? Enumerable.Range(0, width).ToDictionary(i => $"signal{i}", i => (object)(index + i + 0.5))
                        : signals == 0
                        ? new() { ["temperature"] = index + 0.5, ["online"] = index % 2 == 0, ["sensor"] = "probe'01" }
                        : new() { [$"signal{index / devices % signals}"] = index + 0.5 }
                }));
            }
            var offsets = await mq.PublishManyAsync(topic, entries, token);
            if (offsets.Count != batch || offsets.Where((value, i) => value != first + i).Any())
                throw new InvalidOperationException("预置位点不连续。");
        }

        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        if (prefix)
        {
            await receipts.VerifyPrefixAsync(worker, mq, topic, token);
            await VerifyAsync(connection, topic, ids, total, start, signals, token);
            Console.WriteLine("receipt prefix offsets=0,2,2,4 posts=1 gets=3 physical=4");
            return 0;
        }
        // 仅监听当前独立进程的主订阅，绝不把重试、死信或预热耗时算作成功吞吐。
        using var listener = new MeterListener();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long confirmed = 0, begin = 0;
        double elapsed = 0;
        var stores = new List<double>(rounds);
        var periods = new List<double>(rounds);
        var inbox = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        long previous = 0, fieldCount = 0, points = 0;
        int sql = 0;
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && (instrument.Name is "delivery.messages" or "telemetry.store" or "telemetry.sql"
                    || native && (instrument.Name.StartsWith("telemetry.inbox.", StringComparison.Ordinal)
                        || instrument.Name is "telemetry.fields" or "telemetry.points")))
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (begin == 0) return;
            if (instrument.Name == "telemetry.sql") sql++;
            else if (instrument.Name == "telemetry.store") stores.Add(value);
            else
            {
                if (!inbox.TryGetValue(instrument.Name, out var samples))
                    inbox.Add(instrument.Name, samples = []);
                samples.Add(value);
            }
        });
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            if (instrument.Name != "delivery.messages")
            {
                if (begin == 0) return;
                if (instrument.Name == "telemetry.fields")
                    fieldCount += count;
                else if (tags.Length == 1 && tags[0].Value is "confirmed")
                    points += count;
                else
                    done.TrySetException(new InvalidOperationException("回环遥测出现非成功的写入结果。"));
                return;
            }
            if (tags.Length != 2 || tags[0].Value is not "telemetry-data") return;
            if (tags[1].Value is not "completed" || count != batch)
            {
                done.TrySetException(new InvalidOperationException("非正常确认或拉取规模发生变化。"));
                return;
            }
            confirmed += count;
            if (receipt && (receipts.Posts != confirmed / batch || receipts.Gets != 0))
            {
                done.TrySetException(new InvalidOperationException("每批必须只提交一次多设备写入且无需补查。"));
                return;
            }
            long now = Stopwatch.GetTimestamp();
            if (confirmed == warmup * batch) begin = now;
            else if (begin != 0) periods.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
            previous = now;
            if (confirmed == total)
            {
                elapsed = Stopwatch.GetElapsedTime(begin, now).TotalSeconds;
                done.TrySetResult();
            }
        });
        listener.Start();
        await ConsumeAsync(worker, done.Task, token);
        var stats = await mq.GetStatsAsync(topic, token);
        if (stats.NextOffset != total || stats.ConsumerOffsets["iotsharp"] != total || stores.Count != rounds)
            throw new InvalidOperationException("消费位点或批次数不符。");
        await VerifyAsync(connection, topic, ids, total, start, signals, token, native);
        if (native)
        {
            await CheckInboxAsync(connection, topic, total, token, incremental);
            int acknowledgements = rounds * batch;
            int Calls(string name) => inbox.GetValueOrDefault("telemetry.inbox." + name)?.Count ?? 0;
            if (points != acknowledgements || fieldCount != acknowledgements * width || periods.Count != rounds
                || elapsed <= 0 || Calls("decide_ack") != (combine ? rounds : 0)
                || Calls("ingest") != (expectIngest ? rounds : 0)
                || Calls("register") != (expectIngest ? 0 : rounds) || Calls("result") != (expectIngest ? 0 : rounds)
                || Calls("ack") != (combine ? 0 : rounds) || Calls("decide") != (combine ? 0 : rounds))
                throw new InvalidOperationException($"回执、业务决定或字段计数不符。points={points}, fields={fieldCount}, "
                    + $"ingest={Calls("ingest")}, register={Calls("register")}, result={Calls("result")}, "
                    + $"decide_ack={Calls("decide_ack")}, decide={Calls("decide")}, ack={Calls("ack")}");
            periods.Sort();
            double Percentile(double p) => periods[(int)Math.Ceiling(periods.Count * p) - 1];
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode, width, devices, warmup, batch, rounds, incremental, verified = total, confirmed = acknowledgements,
                points, fieldCount, elapsed, messagesPerSecond = acknowledgements / elapsed, fieldsPerSecond = fieldCount / elapsed,
                p50AckCycleMs = Percentile(.5), p95AckCycleMs = Percentile(.95), p99AckCycleMs = Percentile(.99),
                stages = inbox.ToDictionary(p => p.Key, p => new { calls = p.Value.Count, meanMs = p.Value.Average() })
            }));
            return 0;
        }
        int lineWrites = line ? lineStorage.Writes - warmup : 0;
        int receiptWrites = receipt ? receipts.Posts - warmup : 0;
        if (line && (lineWrites != rounds || sql != 0) || receipt && (receiptWrites != rounds || sql != 0)
            || !line && !receipt && signals != 0 && sql != rounds * ((batch + 127) / 128))
            throw new InvalidOperationException("交替字段写入请求数量不符。");
        stores.Sort();
        Console.WriteLine(FormattableString.Invariant(
            $"catchup grouped={grouped} signals={signals} devices={devices} rounds={rounds} batch={batch} verified={total} sql={sql} line={lineWrites} receipt={receiptWrites} storeMs={stores.Average():F2} p95StoreMs={stores[(int)Math.Ceiling(rounds * .95) - 1]:F2} completedPerSecond={rounds * batch / elapsed:F2} journalBytes={receipts?.JournalBytes ?? 0}"));
        return 0;
    }

    /// <summary>空旧布局与两个新分区仅在本轮空库中初始化。</summary>
    internal static async Task PreparePartitionsAsync(IServiceProvider provider, string connection, SndbMqClient mq,
        bool incremental, CancellationToken token)
    {
        var options = provider.GetRequiredService<IOptions<SonnetMqEventBusOptions>>().Value;
        const string group = "iotsharp";
        if (await mq.EnsureConsumerGroupAsync(SonnetMqEventBusTopics.AttributeData, group, token) != 0)
            throw new InvalidOperationException("旧属性布局必须为空。");
        foreach (var source in SonnetMqEventBusTopics.GetSubscriptions(options))
        {
            token.ThrowIfCancellationRequested();
            if (source.Kind is not (SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.AttributeData))
                continue;
            if (await mq.EnsureConsumerGroupAsync(source.Topic, group, token) != 0)
                throw new InvalidOperationException("新分区必须为空。");
            if (source.Kind == SonnetMqEventKinds.TelemetryData)
                await CheckInboxAsync(connection, source.Topic, 0, token, incremental);
        }
    }

    /// <summary>分区独立拉取和确认，计时跨两路最先完成的两个批次至所有批次完成。每路单独核验物理点。</summary>
    private static async Task<int> MeasurePartitionsAsync(IServiceProvider provider, string connection, SndbMqClient mq,
        Guid[] ids, DateTime start, int width, int batch, int rounds, string mode, CancellationToken token)
    {
        const int warmup = 2;
        var options = provider.GetRequiredService<IOptions<SonnetMqEventBusOptions>>().Value;
        var partitions = ids.GroupBy(id => SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.TelemetryData, id, options))
            .ToDictionary(g => g.Key, g => g.ToArray());
        int total = (rounds + warmup) * batch, perTopic = total / 2;
        if (partitions.Count != 2 || partitions.Values.Any(group => group.Length != ids.Length / 2) || perTopic % batch != 0)
            throw new InvalidOperationException("双分区负载必须等量、整批。");
        foreach (var (topic, group) in partitions)
        {
            for (int first = 0; first < perTopic; first += batch)
            {
                token.ThrowIfCancellationRequested();
                var entries = Enumerable.Range(first, batch).Select(index => new SndbMqPublishEntry(
                    JsonSerializer.SerializeToUtf8Bytes(new PlayloadData
                    {
                        DeviceId = group[index % group.Length], ts = start.AddMilliseconds(index),
                        DataCatalog = DataCatalog.TelemetryData, DataSide = DataSide.ClientSide,
                        MsgBody = Enumerable.Range(0, width).ToDictionary(i => $"signal{i}", i => (object)(index + i + 0.5))
                    }))).ToArray();
                var offsets = await mq.PublishManyAsync(topic, entries, token);
                if (offsets.Count != batch || offsets.Where((value, i) => value != first + i).Any())
                    throw new InvalidOperationException("双分区预置位点不连续。");
            }
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var periods = new List<double>(rounds);
        var gate = new object();
        long begin = 0, previous = 0, confirmed = 0;
        int ingests = 0, completions = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name is "delivery.messages" or "telemetry.inbox.ingest" or "telemetry.inbox.decide_ack")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (instrument.Name == "telemetry.inbox.ingest") Interlocked.Increment(ref ingests);
            else Interlocked.Increment(ref completions);
        });
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            if (tags.Length != 2 || tags[0].Value is not "telemetry-data") return;
            if (tags[1].Value is not "completed" || count != batch)
            {
                done.TrySetException(new InvalidOperationException("双分区发生重试、非完整批次或异常交付。"));
                return;
            }
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                confirmed += count;
                if (confirmed == warmup * batch) begin = now;
                else if (begin != 0) periods.Add(Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds);
                previous = now;
                if (confirmed == total) done.TrySetResult();
            }
        });
        listener.Start();
        await ConsumeAsync(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single(), done.Task, token);
        if (confirmed != total || periods.Count != rounds || ingests != rounds + warmup || completions != rounds + warmup)
            throw new InvalidOperationException($"联合摄取或确认批次不符。confirmed={confirmed} ingests={ingests} completions={completions}");
        foreach (var (topic, group) in partitions)
        {
            var stats = await mq.GetStatsAsync(topic, token);
            if (stats.NextOffset != perTopic || stats.ConsumerOffsets["iotsharp"] != perTopic)
                throw new InvalidOperationException("双分区独立消费位点不符。");
            await CheckInboxAsync(connection, topic, perTopic, token, true);
            await VerifyAsync(connection, topic, group, perTopic, start, width, token, true);
        }
        periods.Sort();
        double elapsed = Stopwatch.GetElapsedTime(begin, previous).TotalSeconds;
        double Percentile(double p) => periods[(int)Math.Ceiling(periods.Count * p) - 1];
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode, width, devices = ids.Length, partitions = partitions.Count, warmup, batch, rounds,
            verified = total, perTopic, confirmed = rounds * batch, fieldCount = rounds * batch * width, elapsed,
            messagesPerSecond = rounds * batch / elapsed, fieldsPerSecond = rounds * batch * width / elapsed,
            p50AckCycleMs = Percentile(.5), p95AckCycleMs = Percentile(.95), p99AckCycleMs = Percentile(.99)
        }));
        return 0;
    }

    /// <summary>真实双分区隔离检查。冲突消息和后缀不得确认。</summary>
    private static async Task<int> VerifyPartitionIsolationAsync(IServiceProvider provider, string connection, SndbMqClient mq,
        Guid[] ids, DateTime start, CancellationToken token)
    {
        var options = provider.GetRequiredService<IOptions<SonnetMqEventBusOptions>>().Value;
        var publisher = provider.GetRequiredService<IPublisher>();
        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        const string group = "iotsharp";
        var blocked = SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.TelemetryData, ids[0], options);
        var healthy = SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.TelemetryData, ids[1], options);
        if (blocked == healthy)
            throw new InvalidOperationException("分区设备落到相同主题。");

        Task PublishAsync(Guid id, int index, bool conflict = false)
            => publisher.PublishTelemetryData(new PlayloadData
            {
                DeviceId = id, ts = start.AddMilliseconds(index), DataCatalog = DataCatalog.TelemetryData,
                DataSide = DataSide.ClientSide,
                MsgBody = new() { [conflict ? SonnetDBStorage.IngestionKeyField : "signal0"] = index + 0.5 }
            }).WaitAsync(token);

        async Task WaitForProgressAsync(int expected, bool halted)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var check = new HealthCheckContext();
            for (int attempt = 0; attempt < 100; attempt++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var left = await mq.GetStatsAsync(blocked, deadline.Token);
                var right = await mq.GetStatsAsync(healthy, deadline.Token);
                var health = await options.Health.CheckHealthAsync(check, deadline.Token);
                if (left.ConsumerOffsets[group] > 1)
                    throw new InvalidOperationException("冲突消息被越过。");
                if (left.ConsumerOffsets[group] == 1 && right.ConsumerOffsets[group] == expected
                    && (halted ? health.Status == HealthStatus.Unhealthy && health.Description!.Contains(blocked, StringComparison.Ordinal)
                        : health.Status == HealthStatus.Healthy))
                    return;
                if (attempt % 20 == 0)
                    Console.WriteLine($"partition sample blocked={left.ConsumerOffsets[group]} healthy={right.ConsumerOffsets[group]} status={health.Status}");
                await Task.Delay(180, deadline.Token);
            }
            throw new TimeoutException("未观察到预期的分区进度与独立故障状态。");
        }

        await PublishAsync(ids[0], 0);
        await PublishAsync(ids[1], 0);
        await worker.StartAsync(token);
        try
        {
            await WaitForProgressAsync(1, false);
            await PublishAsync(ids[0], 1, conflict: true);
            await WaitForProgressAsync(1, true);
            await PublishAsync(ids[0], 2);
            await PublishAsync(ids[1], 1);
            await WaitForProgressAsync(2, true);
            var metrics = await publisher.GetMetrics().WaitAsync(token);
            var data = metrics.Topics!.Where(t => t.Kind == SonnetMqEventKinds.TelemetryData).ToArray();
            if (data.Length != 2 || data.Count(t => t.PendingTotal == 2 && t.AcknowledgedTotal == 1) != 1
                || data.Count(t => t.PendingTotal == 0 && t.AcknowledgedTotal == 2) != 1)
                throw new InvalidOperationException("分区可观察位点与实际进度不符。");
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        await CheckInboxAsync(connection, blocked, 1, token);
        await CheckInboxAsync(connection, healthy, 2, token);
        await VerifyAsync(connection, blocked, [ids[0]], 1, start, 1, token, true);
        await VerifyAsync(connection, healthy, [ids[1]], 2, start, 1, token, true);
        Console.WriteLine("partition verified blocked=1 pending=2 healthy=2 pending=0 physical=3");
        return 0;
    }

    /// <summary>只对当前独立回环测试库启用保护。最后核实归档证明、实际消费位点和清空的活动窗口。</summary>
    internal static async Task CheckInboxAsync(string connection, string topic, int through, CancellationToken token,
        bool incremental = false)
    {
        var builder = new SndbConnectionStringBuilder(connection);
        var url = new Uri(builder.ResolveBaseUrl());
        var database = builder.ResolveDatabase();
        if (!url.IsLoopback || url.Host != "127.0.0.1" || !database.StartsWith("ingest_", StringComparison.Ordinal)
            || !Guid.TryParseExact(database[7..], "N", out _) || !Guid.TryParseExact(builder.Token, "N", out _))
            throw new InvalidOperationException("原生消费联调必须使用独立回环库。");
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = url, Timeout = TimeSpan.FromSeconds(10)
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
        async Task VerifyActionAsync(string action)
        {
            using var response = await http.PostAsJsonAsync($"/v1/db/{database}/mq/{topic}/inbox",
                new { consumerGroup = "iotsharp", action, offset = through, receiptDatabase = database }, token);
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var state = result.RootElement;
            bool actualIncremental = state.TryGetProperty("incremental", out var flag) && flag.GetBoolean();
            if (state.GetProperty("nextOffset").GetInt64() != through
                || state.GetProperty("receiptDatabase").GetString() != database || state.GetProperty("batches").GetArrayLength() != 0
                || action == "read" && actualIncremental != incremental
                || through > 0 && Convert.FromHexString(state.GetProperty("lastProof").GetString()!).Length != 32)
                throw new InvalidOperationException($"合成收件箱 {action} 的确认位点、格式、凭证或批次状态不符。");
        }
        if (through == 0)
        {
            await VerifyActionAsync("enable");
            if (incremental)
                await VerifyActionAsync("enable_incremental");
        }
        await VerifyActionAsync("read");
    }

    /// <summary>监听器收到预期的最后一次确认后停止拉取。失败或超时也关闭后台订阅。</summary>
    private static async Task ConsumeAsync(SonnetMqEventBusWorker worker, Task done, CancellationToken token)
    {
        await worker.StartAsync(token);
        try
        {
            await done.WaitAsync(TimeSpan.FromSeconds(60), token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
    }

    /// <summary>每个设备只查一次，逐行比对设备内顺序、时间、原始位点摄取键和全部业务字段。</summary>
    private static async Task VerifyAsync(string connection, string topic, Guid[] ids, int total, DateTime start,
        int signals, CancellationToken token, bool dense = false)
    {
        await using var db = new SndbConnection(connection);
        await db.OpenAsync(token);
        var first = new DateTimeOffset(start).ToUnixTimeMilliseconds();
        var fields = signals == 0 ? "temperature, online, sensor"
            : string.Join(", ", Enumerable.Range(0, signals).Select(i => $"signal{i}"));
        for (int device = 0; device < ids.Length; device++)
        {
            token.ThrowIfCancellationRequested();
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT time, __iotsharp_ingestion_key, {fields} FROM TelemetryData_{ids[device]:N} WHERE time >= {first} ORDER BY time ASC LIMIT {total / ids.Length + 2}";
            await using var reader = await command.ExecuteReaderAsync(token);
            for (int row = device; row < total; row += ids.Length)
            {
                if (!await reader.ReadAsync(token)
                    || reader.GetInt64(0) != first + row
                    || reader.GetString(1) != "sonnetmq:telemetry:" + topic + ":" + row.ToString(CultureInfo.InvariantCulture)
                    || signals == 0 && (reader.GetDouble(2) != row + 0.5 || reader.GetBoolean(3) != (row % 2 == 0)
                        || reader.GetString(4) != "probe'01"))
                    throw new InvalidOperationException($"遥测回读不符，合成位点 {row}。");
                for (int i = 0; i < signals; i++)
                {
                    if (dense ? reader.IsDBNull(i + 2) || reader.GetDouble(i + 2) != row + i + 0.5
                        : i == row / ids.Length % signals ? reader.IsDBNull(i + 2) || reader.GetDouble(i + 2) != row + 0.5
                        : !reader.IsDBNull(i + 2))
                        throw new InvalidOperationException($"稀疏点回读不符，合成位点 {row}，字段 {i}。");
                }
            }
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException("同一设备存在额外遥测。");
        }
    }

    /// <summary>使用正式写入器，从回环平台数据库核实合成设备的租户归属，计时包含本机持久账本。</summary>
    private sealed class ReceiptProbe : IDisposable
    {
        private readonly HttpClient _client;
        private readonly ReceiptHandler _handler;
        private readonly string _database;
        private readonly bool _loseResponses;
        private readonly string _journalPath;
        internal Guid TenantId { get; }
        internal long JournalBytes => new[] { _journalPath, _journalPath + "-wal", _journalPath + "-shm" }
            .Where(File.Exists).Sum(path => new FileInfo(path).Length);
        internal int Posts => _handler.Posts;
        internal int Gets => _handler.Gets;

        internal ReceiptProbe(string connection, string mode, int batches, CancellationToken token)
        {
            var builder = new SndbConnectionStringBuilder(connection);
            var url = new Uri(builder.ResolveBaseUrl());
            _database = builder.ResolveDatabase();
            var root = new DirectoryInfo(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_ROOT")
                ?? throw new InvalidOperationException("缺少隔离联调目录。"));
            if (!url.IsLoopback || url.Host != "127.0.0.1" || !_database.StartsWith("ingest_", StringComparison.Ordinal)
                || !Guid.TryParseExact(_database[7..], "N", out var tenant) || !Guid.TryParseExact(builder.Token, "N", out _)
                || !root.Exists || root.LinkTarget != null || !root.Name.StartsWith("iotsharp-ingest-contract-", StringComparison.Ordinal)
                || root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                throw new InvalidOperationException("只允许使用合同测试创建的回环实例与临时账本。");

            var journal = new FileInfo(Path.Combine(root.FullName, $"{_database}.sqlite"));
            var resume = mode == "telemetry-receipt-resume";
            if (journal.Exists != resume || journal.LinkTarget != null)
                throw new InvalidOperationException("账本的初始状态不符合本轮测试要求。");
            _journalPath = journal.FullName;
            TenantId = tenant;
            _loseResponses = mode == "telemetry-receipt-lost";
            _handler = new ReceiptHandler(_database, resume ? 0 : _loseResponses ? 1 : batches, _loseResponses, token);
            _client = new HttpClient(_handler)
            {
                BaseAddress = url, Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 256 * 1024
            };
            try
            {
                _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
            }
            catch
            {
                _client.Dispose();
                throw;
            }
        }

        internal SonnetDbReceiptWriter CreateWriter(IServiceScopeFactory scopes) =>
            new(_client, _database, id => $"TelemetryData_{id:N}", _journalPath, scopes, 1, 1,
                multiMeasurement: true, compactAcknowledged: true);

        /// <summary>确认前两点后，第三点仍未决时保留队首。原批补查通过后只完成剩余两点。</summary>
        internal async Task VerifyPrefixAsync(SonnetMqEventBusWorker worker, SndbMqClient mq, string topic, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int completions = 0;
            _handler.CheckPrefix = async attempt =>
            {
                var stats = await mq.GetStatsAsync(topic, token);
                int expected = attempt == 1 ? 0 : 2;
                if (stats.NextOffset != 4 || stats.ConsumerOffsets["iotsharp"] != expected || completions != expected / 2)
                    done.TrySetException(new InvalidOperationException($"第 {attempt} 次补查时位点或正常确认量不符。"));
            };
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, source) =>
            {
                if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing" && instrument.Name == "delivery.messages")
                    source.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
            {
                if (tags.Length != 2 || tags[0].Value is not "telemetry-data")
                    return;
                if (tags[1].Value is not "completed" || count != 2)
                    done.TrySetException(new InvalidOperationException("主队列必须先确认两条前缀，再确认两条后缀。"));
                else if (++completions == 2)
                    done.TrySetResult();
            });
            listener.Start();
            await ConsumeAsync(worker, done.Task, token);
            var final = await mq.GetStatsAsync(topic, token);
            if (Posts != 1 || Gets != 3 || completions != 2 || final.NextOffset != 4 || final.ConsumerOffsets["iotsharp"] != 4)
                throw new InvalidOperationException("未决点恢复后的回执请求次数、位点或正常确认量不符。");
        }

        /// <summary>模拟同一批次成功、成功、类型拒绝、成功。丢弃两次真实响应，第二个客户端进程只许查原批次。</summary>
        internal async Task<int> VerifyRecoveryAsync(IServiceProvider services, SonnetDBStorage storage, string topic,
            Guid[] ids, DateTime start, CancellationToken token)
        {
            using var nested = JsonDocument.Parse("""{"编号":[1, 2]}""");
            PlayloadData Message(int i) => new()
            {
                DeviceId = ids[i == 1 ? 1 : 0], ts = start,
                DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.TelemetryData,
                IngestionKey = $"sonnetmq:telemetry:{topic}:{i}",
                MsgBody = new()
                {
                    ["reading"] = i == 2 ? "invalid" : i + 1.0,
                    ["samples"] = long.MaxValue - i, ["online"] = i == 0,
                    ["station"] = $"测点'{i}", ["details"] = nested.RootElement
                }
            };
            PlayloadData[] messages = [Message(0), Message(1), Message(2), Message(3)];
            if (_loseResponses)
            {
                var seed = new[] { Message(0), Message(1) };
                seed[0].ts = seed[1].ts = start.AddSeconds(-1);
                seed[0].IngestionKey = "seed0";
                seed[1].IngestionKey = "seed1";
                var setup = await storage.StoreTelemetryBatchAsync(seed).WaitAsync(token);
                if (!setup.IsComplete || setup.WrittenRows != 2)
                    throw new InvalidOperationException("混合字段建模失败。");
            }
            var effects = new List<(Guid, EventType)>();
            services.GetRequiredService<EventBusOption>().RunRules = (device, _, kind) =>
            {
                effects.Add((device, kind));
                return Task.CompletedTask;
            };
            var subscriber = services.GetRequiredService<ISubscriber>();
            try
            {
                await subscriber.StoreTelemetryDataBatch(messages).WaitAsync(token);
                throw new InvalidOperationException("混合回执被误报成全批完成。");
            }
            catch (SndbServerException ex) when (_loseResponses && ex.Error == "sql_write_recovery_required_telemetry_storage"
                && ex.InnerException?.GetType().Name == "SonnetDbReceiptPendingException")
            {
                if (Posts != 1 || Gets != 1 || effects.Count != 0)
                    throw new InvalidOperationException("未决批次的请求次数或规则执行次数不正确。");
                Console.WriteLine("receipt unknown posts=1 gets=1 effects=0");
                return 0;
            }
            catch (InvalidOperationException ex) when (!_loseResponses && ex.GetType().Name == "TelemetryFieldConflictException")
            {
                if (Posts != 0 || Gets != 1 || !effects.SequenceEqual(new[]
                    {
                        (ids[0], EventType.Telemetry), (ids[0], EventType.TelemetryArray),
                        (ids[1], EventType.Telemetry), (ids[1], EventType.TelemetryArray)
                    }))
                    throw new InvalidOperationException("重启对账没有按连续成功前缀执行规则。");
            }
            // 仅模拟已经独立处理拒绝项后的再次交付。确认前缀不重复执行，已经落盘的后缀也不能重写。
            await subscriber.StoreTelemetryDataBatch(new[] { messages[0], messages[1], messages[3] }).WaitAsync(token);
            if (Posts != 0 || Gets != 1 || effects.Count != 6 || effects[4] != (ids[0], EventType.Telemetry)
                || effects[5] != (ids[0], EventType.TelemetryArray))
                throw new InvalidOperationException("重分批后的规则或写入次数不正确。");
            await VerifyRawAsync([messages[0], messages[3]], token);
            await VerifyRawAsync([messages[1]], token);
            Console.WriteLine("receipt resumed posts=0 gets=1 confirmed=3 rejected=1 effects=6 physical=3");
            return 0;
        }

        /// <summary>普通 SQL 可能合并同毫秒值，使用原始点接口核对每列的物理顺序、类型和基数。</summary>
        private async Task VerifyRawAsync(PlayloadData[] expected, CancellationToken token)
        {
            string[] fields = ["__iotsharp_ingestion_key", "reading", "samples", "online", "station", "details"];
            string[] types = ["string", "float64", "int64", "boolean", "string", "string"];
            var timestamp = new DateTimeOffset(expected[0].ts).ToUnixTimeMilliseconds();
            using var response = await _client.PostAsJsonAsync(
                $"/v1/db/{_database}/measurements/TelemetryData_{expected[0].DeviceId:N}/points-at",
                new { timestamp, fields, limit = 4 }, token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            var columns = json.RootElement.GetProperty("fields");
            if (json.RootElement.GetProperty("timestamp").GetInt64() != timestamp || columns.GetArrayLength() != fields.Length)
                throw new InvalidOperationException("物理点时间或列数不符。");
            for (int i = 0; i < fields.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var values = columns[i].GetProperty("values");
                if (columns[i].GetProperty("name").GetString() != fields[i]
                    || columns[i].GetProperty("type").GetString() != types[i] || values.GetArrayLength() != expected.Length)
                    throw new InvalidOperationException($"物理点类型或条数不符，字段 {fields[i]}。");
                for (int j = 0; j < expected.Length; j++)
                {
                    var value = values[j];
                    var body = expected[j].MsgBody;
                    bool valid = fields[i] switch
                    {
                        "__iotsharp_ingestion_key" => value.GetString() == expected[j].IngestionKey,
                        "reading" => value.GetDouble() == (double)body["reading"],
                        "samples" => value.GetInt64() == (long)body["samples"],
                        "online" => value.GetBoolean() == (bool)body["online"],
                        "details" => value.GetString() == ((JsonElement)body["details"]).GetRawText(),
                        _ => value.GetString() == (string)body[fields[i]]
                    };
                    if (!valid)
                        throw new InvalidOperationException($"物理点值或顺序不符，字段 {fields[i]}，位置 {j}。");
                }
            }
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>只计数真实回执请求。故障模式在收到服务端成功结果后模拟断链。</summary>
    private sealed class ReceiptHandler(string database, int maxPosts, bool loseResponses, CancellationToken stop)
        : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    {
        private readonly string _prefix = $"/v1/db/{database}/points/receipts/";
        internal int Posts { get; private set; }
        internal int Gets { get; private set; }
        internal Func<int, Task> CheckPrefix { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            stop.ThrowIfCancellationRequested();
            var path = request.RequestUri.PathAndQuery;
            if (maxPosts == 0 && request.Method == HttpMethod.Post
                && path.StartsWith($"/v1/db/{database}/measurements/TelemetryData_", StringComparison.Ordinal)
                && path.EndsWith("/points-at", StringComparison.Ordinal))
                return await base.SendAsync(request, token);
            if (!path.StartsWith(_prefix, StringComparison.Ordinal) || !Guid.TryParseExact(path.AsSpan(_prefix.Length), "D", out _))
                throw new InvalidOperationException("未调用多设备回执端点。");
            if (request.Method == HttpMethod.Post)
            {
                if (++Posts > maxPosts)
                    throw new InvalidOperationException("重复提交了回执批次。");
            }
            else if (request.Method != HttpMethod.Get || ++Gets > (CheckPrefix == null ? 1 : 3))
                throw new InvalidOperationException("回执查询越界。");
            else if (CheckPrefix != null)
                await CheckPrefix(Gets);
            var response = await base.SendAsync(request, token);
            if (CheckPrefix != null && Gets < 3)
            {
                // 确认服务端确实已全部写入，再把第三条的响应替换成未知。第三次 GET 返回原始结果。
                using (response)
                {
                    response.EnsureSuccessStatusCode();
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                    var root = json.RootElement;
                    var items = root.GetProperty("items");
                    if (items.GetArrayLength() != 4 || items.EnumerateArray().Any(i => i.GetProperty("status").GetString() != "confirmed"))
                        throw new InvalidOperationException("模拟回执延迟前必须取得四条真实成功结果。");
                    var partial = new
                    {
                        batchId = root.GetProperty("batchId").GetGuid(),
                        payloadSha256 = root.GetProperty("payloadSha256").GetString(),
                        items = Enumerable.Range(0, 4).Select(index => new { index, status = index == 2 ? "unknown" : "confirmed" })
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(partial), Encoding.UTF8, "application/json")
                    };
                }
            }
            if (!loseResponses)
                return response;
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidOperationException($"预期服务端成功后断链，实际状态 {(int)response.StatusCode}。");
                await response.Content.ReadAsByteArrayAsync(token);
                throw new HttpRequestException("合成批次的写入与首次查询响应丢失。");
            }
        }
    }

    /// <summary>仅在一次性回环库比较网络路径。204 没有逐点回执，完成后必须另行回读全部合成数据。</summary>
    private sealed class LoopbackLineStorage : SonnetDBStorage, IStorage, IDisposable
    {
        private readonly HttpClient _client;
        private readonly string _path, _prefix;
        private readonly int _signals;
        private readonly CancellationToken _token;
        private int _next;
        internal int Writes { get; private set; }

        internal LoopbackLineStorage(AppSettings settings, string connection, string topic, int signals, CancellationToken token)
            : base(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings))
        {
            var builder = new SndbConnectionStringBuilder(connection);
            var url = new Uri(builder.ResolveBaseUrl());
            var database = builder.ResolveDatabase();
            if (!url.IsLoopback || url.Host != "127.0.0.1" || !database.StartsWith("ingest_", StringComparison.Ordinal)
                || !Guid.TryParseExact(database[7..], "N", out _) || !Guid.TryParseExact(builder.Token, "N", out _)
                || topic != "iotsharp.services.datastream.telemetrydata" || signals is not (2 or 14))
                throw new InvalidOperationException("只允许向一次性回环实例写入合成点。");
            _token = token;
            _signals = signals;
            _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            {
                BaseAddress = url, Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 4096
            };
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
            _path = $"/api/v2/write?bucket={database}&precision=ms";
            _prefix = $"sonnetmq:telemetry:{topic}:";
        }

        async Task<TelemetryBatchStoreResult> IStorage.StoreTelemetryBatchAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            if (messages.Count is not (4 or 640) || Writes >= 26)
                throw new InvalidOperationException("合成批次越界。");
            var text = new StringBuilder(messages.Count * 160);
            foreach (var message in messages)
            {
                _token.ThrowIfCancellationRequested();
                string key = _prefix + _next.ToString(CultureInfo.InvariantCulture);
                if (message.IngestionKey != key || message.IsRecoveryReplay || message.MsgBody.Count != 1
                    || message.MsgBody.Single() is not { Key: var name, Value: JsonElement number }
                    || !name.StartsWith("signal", StringComparison.Ordinal)
                    || !int.TryParse(name.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out var column)
                    || column < 0 || column >= _signals || name != $"signal{column}" || number.GetDouble() != _next + 0.5)
                    throw new InvalidOperationException("仅支持顺序生成的单数值字段。");
                text.Append(CultureInfo.InvariantCulture,
                    $"TelemetryData_{message.DeviceId:N} signal{column}={number.GetDouble():R},__iotsharp_ingestion_key=\"{key}\" {new DateTimeOffset(message.ts).ToUnixTimeMilliseconds()}\n");
                _next++;
            }
            using var body = new StringContent(text.ToString(), Encoding.UTF8, "text/plain");
            Writes++;
            using var response = await _client.PostAsync(_path, body, _token);
            if (response.StatusCode != HttpStatusCode.NoContent)
                throw new InvalidOperationException($"回环多设备写入未确认，状态码 {(int)response.StatusCode}。");
            return new TelemetryBatchStoreResult(true, [], messages.Count);
        }

        public void Dispose() => _client.Dispose();
    }
}
