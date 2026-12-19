using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
        bool smoke = mode.EndsWith("-smoke", StringComparison.Ordinal), grouped = mode != "telemetry-ordered";
        bool line = mode.StartsWith("telemetry-line", StringComparison.Ordinal);
        int signals = line || mode.StartsWith("telemetry-changing", StringComparison.Ordinal) ? (smoke ? 2 : 14) : 0;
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
        using var lineStorage = line ? new LoopbackLineStorage(settings, connection, topic, signals, token) : null;
        var storage = lineStorage ?? new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        services.AddSingleton<IStorage>(storage);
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
        if (signals > 0)
        {
            // 两种单字段负载预先登记完全相同的列。计时和回读均排除这批建模点。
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
                    MsgBody = signals == 0
                        ? new() { ["temperature"] = index + 0.5, ["online"] = index % 2 == 0, ["sensor"] = "probe'01" }
                        : new() { [$"signal{index / devices % signals}"] = index + 0.5 }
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
        await VerifyAsync(connection, topic, ids, total, start, signals, token);
        int lineWrites = line ? lineStorage.Writes - warmup : 0;
        if (line && (lineWrites != rounds || sql != 0) || !line && signals != 0 && sql != rounds * ((batch + 127) / 128))
            throw new InvalidOperationException("交替字段写入请求数量不符。");
        stores.Sort();
        Console.WriteLine(FormattableString.Invariant(
            $"catchup grouped={grouped} signals={signals} devices={devices} rounds={rounds} batch={batch} verified={total} sql={sql} line={lineWrites} storeMs={stores.Average():F2} p95StoreMs={stores[(int)Math.Ceiling(rounds * .95) - 1]:F2} completedPerSecond={rounds * batch / elapsed:F2}"));
        return 0;
    }

    /// <summary>每个设备只查一次，逐行比对设备内顺序、时间、原始位点摄取键和全部业务字段。</summary>
    private static async Task VerifyAsync(string connection, string topic, Guid[] ids, int total, DateTime start,
        int signals, CancellationToken token)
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
                    if (i == row / ids.Length % signals ? reader.IsDBNull(i + 2) || reader.GetDouble(i + 2) != row + 0.5
                        : !reader.IsDBNull(i + 2))
                        throw new InvalidOperationException($"稀疏点回读不符，合成位点 {row}，字段 {i}。");
                }
            }
            if (await reader.ReadAsync(token))
                throw new InvalidOperationException("同一设备存在额外遥测。");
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
