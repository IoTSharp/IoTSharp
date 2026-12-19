using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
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
        bool smoke = mode == "telemetry-smoke", grouped = mode != "telemetry-ordered";
        int batch = smoke ? 4 : 640, rounds = smoke ? 1 : 24, devices = smoke ? 2 : 124;
        const int warmup = 2;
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
        services.AddSingleton<IStorage>(new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings)));
        var health = services.AddHealthChecks();
        services.AddEventBus(o =>
        {
            o.AppSettings = settings;
            o.EventBusMQ = connection;
            o.HealthChecks = health;
            o.RunRules = (_, _, _) => throw new InvalidOperationException("合成空规则预查未能确认。");
            o.UseSonnetMQ();
        });
        services.Configure<SonnetMqEventBusOptions>(o => o.TelemetryPullBatchSize = batch);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var rules = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null,
            provider.GetRequiredService<IEasyCachingProviderFactory>());
        provider.GetRequiredService<EventBusOption>().HasNoTelemetryRulesAsync = async messages =>
            (await rules.SelectTelemetryRuleMessagesAsync(messages)).Messages.Count == 0;
        var mq = provider.GetRequiredService<SndbMqClient>();
        var ids = Enumerable.Range(0, devices).Select(_ => Guid.NewGuid()).ToArray();
        var start = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
        if (await mq.EnsureConsumerGroupAsync(topic, "iotsharp", token) != 0)
            throw new InvalidOperationException("合成队列必须从零开始。");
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
                    MsgBody = new() { ["temperature"] = index + 0.5, ["online"] = index % 2 == 0, ["sensor"] = "probe'01" }
                }));
            }
            var offsets = await mq.PublishManyAsync(topic, entries, token);
            if (offsets.Count != batch || offsets.Where((value, i) => value != first + i).Any())
                throw new InvalidOperationException("预置位点不连续。");
        }

        // 仅监听当前独立进程的主订阅，绝不把重试、死信或预热耗时算作成功吞吐。
        using var listener = new MeterListener();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long confirmed = 0, begin = 0;
        double elapsed = 0;
        var stores = new List<double>(rounds);
        int sql = 0;
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name is "delivery.messages" or "telemetry.store" or "telemetry.sql")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (begin == 0) return;
            if (instrument.Name == "telemetry.sql") sql++;
            else stores.Add(value);
        });
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            if (tags.Length != 2 || tags[0].Value is not "telemetry-data") return;
            if (tags[1].Value is not "completed" || count != batch)
            {
                done.TrySetException(new InvalidOperationException("非正常确认或拉取规模发生变化。"));
                return;
            }
            confirmed += count;
            if (confirmed == warmup * batch) begin = Stopwatch.GetTimestamp();
            if (confirmed == total)
            {
                elapsed = Stopwatch.GetElapsedTime(begin).TotalSeconds;
                done.TrySetResult();
            }
        });
        listener.Start();
        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        await worker.StartAsync(token);
        try
        {
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60), token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        var stats = await mq.GetStatsAsync(topic, token);
        if (stats.NextOffset != total || stats.ConsumerOffsets["iotsharp"] != total || stores.Count != rounds)
            throw new InvalidOperationException("消费位点或批次数不符。");
        await VerifyAsync(connection, topic, ids, total, start, token);
        stores.Sort();
        Console.WriteLine(FormattableString.Invariant(
            $"catchup grouped={grouped} devices={devices} rounds={rounds} batch={batch} verified={total} sql={sql} storeMs={stores.Average():F2} p95StoreMs={stores[(int)Math.Ceiling(rounds * .95) - 1]:F2} completedPerSecond={rounds * batch / elapsed:F2}"));
        return 0;
    }

    /// <summary>每个设备只查一次，逐行比对设备内顺序、时间、原始位点摄取键和全部业务字段。</summary>
    private static async Task VerifyAsync(string connection, string topic, Guid[] ids, int total, DateTime start, CancellationToken token)
    {
        await using var db = new SndbConnection(connection);
        await db.OpenAsync(token);
        for (int device = 0; device < ids.Length; device++)
        {
            token.ThrowIfCancellationRequested();
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT time, __iotsharp_ingestion_key, temperature, online, sensor FROM TelemetryData_{ids[device]:N} ORDER BY time ASC LIMIT {total / ids.Length + 2}";
            await using var reader = await command.ExecuteReaderAsync(token);
            for (int row = device; row < total; row += ids.Length)
            {
                if (!await reader.ReadAsync(token)
                    || reader.GetInt64(0) != new DateTimeOffset(start).ToUnixTimeMilliseconds() + row
                    || reader.GetString(1) != "sonnetmq:telemetry:" + topic + ":" + row.ToString(CultureInfo.InvariantCulture)
                    || reader.GetDouble(2) != row + 0.5 || reader.GetBoolean(3) != (row % 2 == 0)
                    || reader.GetString(4) != "probe'01")
                    throw new InvalidOperationException($"遥测回读不符，合成位点 {row}。");
            }
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException("同一设备存在额外遥测。");
        }
    }
}
