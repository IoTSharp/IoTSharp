#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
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
using IoTSharp.Services;
using IoTSharp.SonnetDb.Contracts;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Data.Mq;
using SonnetDB.EntityFrameworkCore.Extensions;

namespace IoTSharp.Benchmarks.Load;

/// <summary>只在独立回环实例生成测试库。实际执行消息发布、消费、规则回调、ACK 与只读核验。</summary>
internal static class SonnetDbIngestionRunner
{
    private const string Telemetry = "iotsharp.services.datastream.telemetrydata";
    private const string Attribute = "iotsharp.services.datastream.attributedata";

    /// <summary>运行前须启动一次性测试实例。仅接受回环端口和专用的随机测试凭据，不读取应用配置。</summary>
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || !ushort.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port < 1024 || args[2] is not ("smoke" or "single" or "batch"
                or "attribute-smoke" or "attribute-default" or "attribute-batch"
                or "attribute-profile-smoke" or "attribute-profile-64" or "attribute-profile-128" or "attribute-profile-256"
                or "attribute-profile-128-cache-smoke" or "attribute-profile-128-cache"
                or "attribute-profile-128-cache-native-smoke" or "attribute-profile-128-cache-native"
                or "attribute-profile-256-watermark" or "attribute-profile-256-16" or "attribute-profile-256-16-watermark"
                or "telemetry-1-smoke" or "telemetry-28-smoke" or "telemetry-1-combined-smoke"
                or "telemetry-1" or "telemetry-28" or "telemetry-1-combined" or "telemetry-28-combined"
                or "telemetry-1-ingest-fallback-smoke" or "telemetry-1-combined-ingest-smoke"
                or "telemetry-1-combined-ingest" or "telemetry-28-combined-ingest"
                or "telemetry-1-combined-ingest-incremental-smoke"
                or "telemetry-1-combined-ingest-incremental" or "telemetry-28-combined-ingest-incremental"
                or "telemetry-1-combined-ingest-incremental-2p-smoke"
                or "telemetry-1-combined-ingest-incremental-2p" or "telemetry-28-combined-ingest-incremental-2p"
                or "telemetry-partitions-smoke"
                or "telemetry-smoke" or "telemetry-ordered" or "telemetry-grouped"
                or "telemetry-receipt-smoke" or "telemetry-receipt" or "telemetry-receipt-lost" or "telemetry-receipt-resume"
                or "telemetry-receipt-prefix"
                or "telemetry-changing-smoke" or "telemetry-changing" or "telemetry-line-smoke" or "telemetry-line")
            || !Guid.TryParseExact(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_TOKEN"), "N", out var secret)
            || !Guid.TryParseExact(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_READER"), "N", out var readOnly)
            || readOnly == secret)
            return 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var token = deadline.Token;
        var endpoint = $"http://127.0.0.1:{port}";
        var runId = Guid.NewGuid();
        bool cacheProbe = args[2].StartsWith("attribute-profile-128-cache", StringComparison.Ordinal);
        if ((cacheProbe || args[2].StartsWith("telemetry-receipt", StringComparison.Ordinal))
            && (!Guid.TryParseExact(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_ID"), "N", out runId)
                || runId == Guid.Empty || runId == secret || runId == readOnly))
            return 2;
        var cache = cacheProbe ? AttributeCacheRun.Read(runId) : null;
        string database = $"ingest_{runId:N}";
        string Connection(string url) => $"Data Source=sonnetdb+{url}/{database};Token={secret:N};Timeout=12;Protocol=rest";
        var direct = Connection(endpoint);
        if (args[2].StartsWith("telemetry-", StringComparison.Ordinal))
            return await TelemetryCatchupProbe.RunAsync(direct, Telemetry, args[2], token);
        bool attributes = args[2].StartsWith("attribute-", StringComparison.Ordinal);
        var profile = AttributeProfile.For(args[2]);
        int devices = profile.Devices;
        var settings = new AppSettings
        {
            EventBus = EventBusFramework.SonnetMQ, EventBusMQ = EventBusMQ.SonnetMQ,
            CachingUseIn = attributes ? CachingUseIn.SonnetDB : CachingUseIn.InMemory, ConsumerThreadCount = 1,
            CachingUseSonnetDBKeyspace = "cache", CachingUseSonnetDBNamespace = "probe",
            ConnectionStrings = new Dictionary<string, string>
            {
                ["TelemetryStorage"] = direct + ";AutoCreate=true;RemoteWriteBatchSize=128;RemoteGroupByDevice=true"
            }
        };
        var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        await using var proxy = await FaultProxy.StartAsync(endpoint, token);
        var services = new ServiceCollection();
        services.AddLogging();
        if (attributes)
        {
            services.AddEasyCaching(options => options.UseSonnetDB(config =>
            {
                config.ConnectionString = direct;
                config.Keyspace = settings.CachingUseSonnetDBKeyspace;
                config.Namespace = settings.CachingUseSonnetDBNamespace;
                config.ExpirationScanInterval = TimeSpan.Zero;
            }, "CachingUseIn-SonnetDB"));
        }
        else
            services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        var native = args[2].Contains("-cache-native", StringComparison.Ordinal) ? new NativeUpsertProbe() : null;
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            options.UseSonnetDB(Connection(proxy.BaseUrl));
            if (native != null)
                options.AddInterceptors(native);
        });
        if (attributes && args[2] != "attribute-default")
            services.AddSonnetDbAttributeBatchContext(profile.Capacity, profile.Watermarks);
        if (cache != null)
        {
            services.AddSonnetDbAttributeDeltaWriter(nativeUpsert: native != null);
            // 由本进程的服务容器持有并释放。重启必须重新打开同一份水位，不复用静态对象。
            services.AddSingleton(_ => new QueuedAttributeDeltaCache(cache.Path, 32768));
            if (cache.Partitions == 2)
                services.AddSingleton(sp => SonnetDbReceiptWriter.Create(storage, sp.GetRequiredService<IServiceScopeFactory>(),
                    null, 1, 1, multiMeasurement: true, inboxConnection: direct));
        }
        services.AddSingleton<IStorage>(storage);
        var health = services.AddHealthChecks();
        var effects = new ConcurrentQueue<EventType>();
        services.AddEventBus(options =>
        {
            options.AppSettings = settings;
            options.EventBusMQ = direct;
            options.HealthChecks = health;
            if (!attributes)
                options.RunRules = (_, _, kind) => { effects.Enqueue(kind); return Task.CompletedTask; };
            options.UseSonnetMQ();
        });
        if (attributes)
            services.Configure<SonnetMqEventBusOptions>(o =>
            {
                o.PullBatchSize = o.AttributeWriteBatchSize = devices;
                o.DataPartitions = cache?.Partitions ?? 1;
            });
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        if (cache != null)
            return await VerifyAttributeCacheAsync(provider, db, settings, proxy, direct, args[2], profile, cache, native, token);
        if (attributes)
            return await VerifyAttributeBatchesAsync(provider, db, settings, proxy, args[2], profile, token);
        var device = new Device { Name = "isolated-ingestion" };
        db.Device.Add(device);
        await db.SaveChangesAsync(token);
        var time = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
        var bus = provider.GetRequiredService<IPublisher>();
        var mq = provider.GetRequiredService<SndbMqClient>();
        // 旁路组仅在隔离的合成库中预先创建。核验前后必须仍处于位点 0。
        if (await mq.EnsureConsumerGroupAsync(Telemetry, "audit", token) != 0)
            throw new InvalidOperationException("测试库存在旧消息。");
        int keys = args[2] == "smoke" ? 2 : 43;
        var fields = Enumerable.Range(1, keys).ToDictionary(i => $"key{i}", i => (object)$"sample-{i}");
        Task PublishAttributes(DateTime at, Dictionary<string, object> body) =>
            bus.PublishAttributeData(new PlayloadData
            {
                DeviceId = device.Id, DataSide = DataSide.ClientSide,
                DataCatalog = DataCatalog.AttributeData, ts = at, MsgBody = body
            }).WaitAsync(token);
        await PublishAttributes(time, fields);
        await PublishAttributes(time, fields.ToDictionary(kv => kv.Key, kv => (object)$"updated-{kv.Key}"));
        await PublishAttributes(time.AddMinutes(-1), new() { ["key1"] = "old", ["missing"] = "backfill" });
        await bus.PublishTelemetryData(new PlayloadData
        {
            DeviceId = device.Id, DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.TelemetryData,
            ts = time, MsgBody = new() { ["temperature"] = 23.5, ["online"] = true }
        }).WaitAsync(token);

        proxy.Events.Clear();
        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        await worker.StartAsync(token);
        bool confirmed = false;
        try
        {
            for (int i = 0; i < 120; i++)
            {
                var attributeStats = await mq.GetStatsAsync(Attribute, token);
                if (attributeStats.ConsumerOffsets.GetValueOrDefault("iotsharp") == 3
                    && (await mq.GetStatsAsync(Telemetry, token)).ConsumerOffsets.GetValueOrDefault("iotsharp") == 1)
                {
                    confirmed = true;
                    break;
                }
                if (i % 20 == 0) Console.WriteLine($"等待回环队列确认，已执行 {effects.Count} 次规则回调。");
                await Task.Delay(150, token);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        var requests = proxy.Events.ToArray();
        int batch = requests.Count(e => e.Path.EndsWith("/sql/batch", StringComparison.Ordinal));
        int single = requests.Count(e => e.Path.Contains("/transactions/", StringComparison.Ordinal)
            && e.Path.EndsWith("/sql", StringComparison.Ordinal));
        Console.WriteLine(JsonSerializer.Serialize(new { keys, confirmed, single, batch, effects = effects.Count }));
        if (!confirmed || effects.Count(e => e == EventType.Attribute) != 3
            || effects.Count(e => e == EventType.Telemetry) != 1 || effects.Count(e => e == EventType.TelemetryArray) != 1)
            throw new InvalidOperationException("确认或规则调用次数不符。");
        var rows = await db.AttributeLatest.AsNoTracking().ToDictionaryAsync(x => x.KeyName, token);
        if (rows.Count != keys + 1 || rows["missing"].Value_String != "backfill" || rows["missing"].DateTime != time.AddMinutes(-1)
            || fields.Keys.Any(k => rows[k].DeviceId != device.Id || rows[k].DateTime != time || rows[k].Value_String != $"updated-{k}"))
            throw new InvalidOperationException("属性最新值或补报时间不符。");
        string? AuditSettings(string key) => key switch
        {
            "IOTSHARP_AUDIT_ENDPOINT" => endpoint,
            "IOTSHARP_AUDIT_TOKEN" => readOnly.ToString("N"),
            "IOTSHARP_AUDIT_GROUP" => "audit",
            "IOTSHARP_AUDIT_MQ_DATABASE" or "IOTSHARP_AUDIT_TS_DATABASE" or "IOTSHARP_AUDIT_CONTROL_DATABASE" => database,
            _ => null
        };
        if (await TelemetryAudit.RunAsync(["--audit-telemetry", "stats"], Console.Out, AuditSettings, token) != 0
            || await TelemetryAudit.RunAsync(["--audit-telemetry", "0", "1"], Console.Out, AuditSettings, token) != 0)
            throw new InvalidOperationException("未能核对合成遥测。");

        db.DeviceRules.Add(new DeviceRule
        {
            Device = device,
            FlowRule = new FlowRule { RuleId = Guid.NewGuid(), Name = "audit", MountType = EventType.TelemetryArray }
        });
        await db.SaveChangesAsync(token);
        using var report = new System.IO.StringWriter();
        var result = await TelemetryAudit.RunAsync(["--audit-telemetry", "0", "1"], report, AuditSettings, token);
        Console.WriteLine(report.ToString());
        using var receipt = JsonDocument.Parse(report.ToString());
        if (result != 1 || receipt.RootElement.GetProperty("currentBindings").GetString() != "PRESENT"
            || receipt.RootElement.GetProperty("storage").GetString() != "MATCH"
            || (await mq.GetStatsAsync(Telemetry, token)).ConsumerOffsets["audit"] != 0)
            throw new InvalidOperationException("规则绑定或旁路组位点核对失败。");
        if (args[2] == "batch" && (batch != 2 || single != 0)
            || args[2] == "single" && (batch != 0 || single < 2 * keys))
            throw new InvalidOperationException("属性事务请求数量不符。");
        return 0;
    }

    /// <summary>仅由入口白名单决定负载。每轮保留同一设备的全部键，便于核对水位更新的精确范围。</summary>
    private sealed record AttributeProfile(int Devices, int Keys, int Capacity, bool Watermarks, int Cycles)
    {
        internal static AttributeProfile For(string mode)
        {
            bool tiny = mode.EndsWith("-smoke", StringComparison.Ordinal);
            bool measured = mode.StartsWith("attribute-profile-", StringComparison.Ordinal);
            return new(tiny ? 2 : mode.Contains("-16", StringComparison.Ordinal) ? 16 : 8,
                tiny ? 2 : 43, mode switch
                {
                    "attribute-default" or "attribute-profile-64" => 64,
                    _ when mode.StartsWith("attribute-profile-128", StringComparison.Ordinal) => 128,
                    _ => 256
                },
                mode == "attribute-profile-smoke" || mode.EndsWith("-watermark", StringComparison.Ordinal),
                measured ? tiny ? 1 : 4 : 0);
        }
    }

    /// <summary>只接受本轮合同宿主创建的临时目录，首次运行与重启的水位目录状态必须相反。</summary>
    private sealed record AttributeCacheRun(Guid Tenant, string Path, int Partitions, bool Restart)
    {
        internal static AttributeCacheRun Read(Guid id)
        {
            var root = new DirectoryInfo(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_ROOT")
                ?? throw new InvalidOperationException("缺少受控回环目录。"));
            string? phase = Environment.GetEnvironmentVariable("IOTSHARP_INGEST_CACHE_PHASE");
            string? count = Environment.GetEnvironmentVariable("IOTSHARP_INGEST_CACHE_PARTITIONS");
            if (phase is not ("initial" or "restart") || count is not ("1" or "2")
                || !root.Exists || root.LinkTarget != null || !root.Name.StartsWith("iotsharp-ingest-contract-", StringComparison.Ordinal)
                || root.Parent?.FullName != System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath())))
                throw new InvalidOperationException("只允许在受控合同目录内验证属性缓存。");
            var directory = new DirectoryInfo(System.IO.Path.Combine(root.FullName, $"attribute-{id:N}.watermarks"));
            bool restart = phase == "restart";
            if (directory.LinkTarget != null || directory.Exists != restart || File.Exists(directory.FullName))
                throw new InvalidOperationException("属性水位目录不符合当前进程阶段。");
            return new(id, directory.FullName, count == "2" ? 2 : 1, restart);
        }
    }

    /// <summary>只在原生组识别实际发送的条件更新，不保存 SQL 或参数值。常规组不注册命令拦截器，保留 EF 批量能力。</summary>
    private sealed class NativeUpsertProbe : DbCommandInterceptor
    {
        private int _statements;
        internal int Take() => Interlocked.Exchange(ref _statements, 0);

        /// <inheritdoc />
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"DataStorage\"", StringComparison.Ordinal)
                && command.CommandText.Contains("ON CONFLICT", StringComparison.Ordinal))
                Interlocked.Increment(ref _statements);
            return new(result);
        }
    }

    /// <summary>按真实设备路由生成一至两组均匀负载。独立客户端重启时重建相同标识，数据库与水位均不重置。</summary>
    private static async Task<int> VerifyAttributeCacheAsync(IServiceProvider provider, ApplicationDbContext db,
        AppSettings settings, FaultProxy proxy, string connection, string mode, AttributeProfile profile,
        AttributeCacheRun cache, NativeUpsertProbe? native, CancellationToken token)
    {
        var options = provider.GetRequiredService<IOptions<SonnetMqEventBusOptions>>().Value;
        int devices = profile.Devices, keys = profile.Keys;
        var ids = Enumerable.Range(0, cache.Partitions).SelectMany(p => Enumerable.Range(1, 128)
            .Select(n => new Guid(n, 0, 0, new byte[8]))
            .Where(id => SonnetMqEventBusTopics.Partition(id, cache.Partitions) == p).Take(devices)).ToArray();
        var groups = ids.GroupBy(id => SonnetMqEventBusTopics.Route(Attribute, id, options))
            .ToDictionary(g => g.Key, g => g.ToArray());
        if (groups.Count != cache.Partitions || ids.Distinct().Count() != devices * cache.Partitions
            || groups.Values.Any(g => g.Length != devices))
            throw new InvalidOperationException("属性基准要求每分区整批且每台设备只出现一次。");
        var mq = provider.GetRequiredService<SndbMqClient>();
        if (!cache.Restart)
        {
            db.Tenant.Add(new Tenant { Id = cache.Tenant, Name = "attribute-cache" });
            db.Device.AddRange(ids.Select(id => new Device { Id = id, Name = $"sample-{id:N}", TenantId = cache.Tenant }));
            await db.SaveChangesAsync(token);
            if (cache.Partitions == 2)
            {
                if (await mq.EnsureConsumerGroupAsync(Telemetry, "iotsharp", token) != 0)
                    throw new InvalidOperationException("旧遥测队列必须为空。");
                await TelemetryCatchupProbe.CheckInboxAsync(connection, Telemetry, 0, token);
                await TelemetryCatchupProbe.PreparePartitionsAsync(provider, connection, mq, false, token);
            }
            else if (await mq.EnsureConsumerGroupAsync(Attribute, "iotsharp", token) != 0)
                throw new InvalidOperationException("合成属性队列必须为空。");
        }

        var rules = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null!,
            provider.GetRequiredService<IEasyCachingProviderFactory>());
        var pipeline = provider.GetRequiredService<EventBusOption>();
        pipeline.ConfigureTelemetryRuleCheck(rules.RunRules, rules.HasNoTelemetryRulesAsync,
            messages => rules.SelectTelemetryRuleMessagesAsync(messages), rules.HasNoAttributeRulesAsync);
        pipeline.RunRules += rules.RunRules;
        int cycles = profile.Cycles, count = ids.Length;
        long next = cache.Restart ? (cycles * 4 + 2) * devices : 0;
        var start = new DateTime(2026, 12, 10, 1, 0, 0, DateTimeKind.Utc);
        var expected = new Dictionary<(Guid, string), (string Value, DateTime Time)>();
        var clocks = ids.ToDictionary(id => id, _ => new Dictionary<string, long>(StringComparer.Ordinal));
        static string Value(int version, Guid device, int index) => $"{version}-{device:N}-{index}";
        if (cache.Restart)
            foreach (var id in ids)
                for (int i = 0; i < keys; i++)
                {
                    token.ThrowIfCancellationRequested();
                    expected[(id, $"key{i}")] = (Value(cycles, id, i), start.AddSeconds(cycles * 10));
                    clocks[id][$"key{i}"] = start.AddSeconds(cycles * 10 + 4).Ticks;
                }

        async Task VerifyStateAsync()
        {
            foreach (var topic in groups.Keys)
            {
                var stats = await mq.GetStatsAsync(topic, token);
                if (stats.NextOffset != next || !stats.ConsumerOffsets.TryGetValue("iotsharp", out var ack) || ack != next)
                    throw new InvalidOperationException($"属性分区确认不符。expected={next} producer={stats.NextOffset}");
            }
            var rows = await db.AttributeLatest.AsNoTracking().Take(count * (keys + 1) + 1).ToListAsync(token);
            if (rows.Count != expected.Count || rows.Any(row => !expected.TryGetValue((row.DeviceId, row.KeyName), out var value)
                || row.Value_String != value.Value || row.DateTime != value.Time || row.DataSide != DataSide.ClientSide))
                throw new InvalidOperationException($"属性值、实际物化时间或来源不符。offset={next} rows={rows.Count} expected={expected.Count}");
            foreach (var (id, times) in clocks)
            {
                token.ThrowIfCancellationRequested();
                var file = new FileInfo(Path.Combine(cache.Path, $"{cache.Tenant:N}-{id:N}.clock"));
                if (!file.Exists && times.Count == 0)
                    continue;
                if (!file.Exists || file.LinkTarget != null || file.Length is < 2 or > 65536)
                    throw new InvalidDataException("逐设备水位文件缺失或无效。");
                using var stream = file.OpenRead();
                var persisted = await JsonSerializer.DeserializeAsync<Dictionary<string, long>>(stream, cancellationToken: token);
                if (persisted == null || times.Count != persisted.Count || times.Any(p => persisted.GetValueOrDefault(p.Key) != p.Value))
                    throw new InvalidDataException($"独立时间水位与实际上报不符。offset={next}");
            }
        }
        await VerifyStateAsync();

        var samples = new List<(string Shape, double AckMs, int Reads, int Batches, int Sql, int Native, int Commits,
            long Hits, long Misses, long Writes)>();
        async Task RunBatchAsync(string shape, int seconds, int version)
        {
            token.ThrowIfCancellationRequested();
            var stamp = start.AddSeconds(seconds);
            bool older = shape == "older";
            int inserted = 0, changed = 0, unchanged = 0, ignored = 0;
            SndbMqPublishEntry Entry(Guid id)
            {
                var values = new Dictionary<string, object>(keys);
                for (int i = 0; i < keys; i++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = shape == "mixed" && i == keys - 1 ? keys : i;
                    var key = $"key{index}";
                    var value = Value(version, id, index);
                    if (older || i == 0 && shape is ("one-change" or "mixed"))
                        value += "-delta";
                    values.Add(key, value);
                    if (older)
                        ignored++;
                    else if (!expected.TryGetValue((id, key), out var previous))
                        inserted++;
                    else if (previous.Value != value)
                        changed++;
                    else
                    {
                        unchanged++;
                        clocks[id][key] = stamp.Ticks;
                        continue;
                    }
                    if (!older)
                    {
                        expected[(id, key)] = (value, stamp);
                        clocks[id].Remove(key);
                    }
                }
                return new SndbMqPublishEntry(JsonSerializer.SerializeToUtf8Bytes(new PlayloadData
                {
                    DeviceId = id, ts = stamp, DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.AttributeData,
                    MsgBody = values
                }));
            }
            var payloads = groups.ToDictionary(pair => pair.Key, pair => pair.Value.Select(Entry).ToArray());
            var decisions = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            long received = 0;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, source) =>
            {
                if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                    && instrument.Name is "attribute.fields" or "attribute.cache" or "delivery.messages"
                        or "attribute.pre_read" or "attribute.batch.save")
                    source.EnableMeasurementEvents(instrument);
            };
            int reads = 0;
            // 订阅外层保存计时，才能启用嵌套的属性预读计时。冷启动读数同时校验计数器确实启用。
            listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
            {
                if (instrument.Name == "attribute.pre_read")
                    Interlocked.Increment(ref reads);
            });
            listener.SetMeasurementEventCallback<long>((instrument, quantity, tags, _) =>
            {
                if (instrument.Name != "delivery.messages")
                {
                    if (tags.Length == 1 && tags[0].Value is string outcome)
                        decisions.AddOrUpdate(outcome, quantity, (_, previous) => previous + quantity);
                    return;
                }
                if (tags.Length != 2 || tags[0].Value is not "attribute-data") return;
                if (tags[1].Value is not "completed" || quantity != devices)
                    done.TrySetException(new InvalidOperationException("属性缓存未按完整设备批次确认。"));
                else if (Interlocked.Add(ref received, quantity) == count)
                    done.TrySetResult(Stopwatch.GetTimestamp());
            });
            listener.Start();
            proxy.Events.Clear();
            native?.Take();
            long begin = Stopwatch.GetTimestamp();
            await Task.WhenAll(payloads.Select(async pair =>
            {
                var offsets = await mq.PublishManyAsync(pair.Key, pair.Value, token);
                if (offsets.Count != devices || offsets.Where((offset, i) => offset != next + i).Any())
                    throw new InvalidOperationException("属性分区生产位点不连续。");
            }));
            long end;
            try
            {
                end = await done.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            }
            catch (Exception ex) when (native != null && !token.IsCancellationRequested)
            {
                var failure = proxy.Events.FirstOrDefault(e => e.Status is < 200 or >= 300 || e.ResponseDropped);
                throw new InvalidOperationException($"原生条件写入未获得完整 ACK，禁止回退 EF。shape={shape} "
                    + $"nativeCommands={native.Take()} httpError={failure?.Status}", ex);
            }
            var requests = proxy.Events.ToArray();
            int batches = requests.Count(e => e.Path.EndsWith("/sql/batch", StringComparison.Ordinal));
            int sql = requests.Count(e => e.Path.Contains("/transactions/", StringComparison.Ordinal)
                && e.Path.EndsWith("/sql", StringComparison.Ordinal));
            int commits = requests.Count(e => e.Path.EndsWith("/commit", StringComparison.Ordinal));
            int upserts = native?.Take() ?? 0;
            // 该组全部为同一类型，每分区事务最多 48 行一条语句，分区之间不能共享批次。
            int expectedSql = ((inserted + changed) / cache.Partitions + 47) / 48 * cache.Partitions;
            if (native != null && (upserts != expectedSql || sql != expectedSql || batches != 0))
                throw new InvalidOperationException($"原生条件写入未按预期执行。shape={shape} "
                    + $"expected={expectedSql} native={upserts} transactionSql={sql} efBatches={batches}");
            long written = decisions.GetValueOrDefault("written");
            long hits = decisions.GetValueOrDefault("hit"), misses = decisions.GetValueOrDefault("miss");
            if (received != count || decisions.GetValueOrDefault("inserted") != inserted
                || decisions.GetValueOrDefault("changed") != changed || decisions.GetValueOrDefault("unchanged") != unchanged
                || decisions.GetValueOrDefault("older") != ignored || written != inserted + changed
                || hits + misses != count * keys || shape == "same" && (misses > 0 || reads > 0)
                || shape == "insert" && (hits > 0 || reads != cache.Partitions)
                || written == 0 && (batches != 0 || sql != 0 || commits != 0)
                || written > 0 && (native == null && batches < cache.Partitions || commits != cache.Partitions)
                || requests.Any(e => e.Status is < 200 or >= 300 || e.ResponseDropped))
                throw new InvalidOperationException($"属性差量判定不符。shape={shape} expectedWrites={inserted + changed} "
                    + $"reads={reads} batches={batches} commits={commits} counters={JsonSerializer.Serialize(decisions)}");
            next += devices;
            await VerifyStateAsync();
            samples.Add((shape, Stopwatch.GetElapsedTime(begin, end).TotalMilliseconds, reads, batches, sql, upserts,
                commits, hits, misses, written));
        }

        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        await worker.StartAsync(token);
        try
        {
            if (!cache.Restart)
            {
                await RunBatchAsync("insert", 0, 0);
                for (int cycle = 1; cycle <= cycles; cycle++)
                {
                    token.ThrowIfCancellationRequested();
                    int end = cycle * 10;
                    await RunBatchAsync("same", end - 8, cycle - 1);
                    await RunBatchAsync("older", end - 9, cycle - 1);
                    await RunBatchAsync("one-change", end - 6, cycle - 1);
                    await RunBatchAsync("all-change", end, cycle);
                }
                await RunBatchAsync("same", cycles * 10 + 4, cycles);
            }
            else
            {
                // 旧值时间晚于物化时间、早于最后一次同值上报。只从表恢复会错误覆盖原值。
                await RunBatchAsync("older", cycles * 10 + 1, cycles);
                await RunBatchAsync("same", cycles * 10 + 8, cycles);
                await RunBatchAsync("mixed", cycles * 10 + 9, cycles);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        foreach (var shape in samples.GroupBy(sample => sample.Shape))
        {
            token.ThrowIfCancellationRequested();
            double ms = shape.Sum(s => s.AckMs);
            int confirmed = shape.Count() * count;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode, cache.Partitions, cache.Restart, shape = shape.Key, devices, keys, confirmed,
                verified = confirmed * keys, hits = shape.Sum(s => s.Hits), misses = shape.Sum(s => s.Misses),
                written = shape.Sum(s => s.Writes), preReads = shape.Sum(s => s.Reads),
                sqlBatches = shape.Sum(s => s.Batches), transactionSql = shape.Sum(s => s.Sql),
                nativeUpserts = shape.Sum(s => s.Native), commits = shape.Sum(s => s.Commits),
                meanAckMs = ms / shape.Count(), messagesPerSecond = 1000d * confirmed / ms, fieldsPerSecond = 1000d * confirmed * keys / ms
            }));
        }
        return 0;
    }

    /// <summary>每轮用实际确认位点和逐键读回核验。计时覆盖批量发布至收到完成确认，不包含探针自身的回读。</summary>
    private static async Task<int> VerifyAttributeBatchesAsync(IServiceProvider provider, ApplicationDbContext db,
        AppSettings settings, FaultProxy proxy, string mode, AttributeProfile profile, CancellationToken token)
    {
        int keys = profile.Keys, maxBatch = profile.Capacity, devices = profile.Devices;
        bool measured = profile.Cycles > 0;
        var samples = new List<(string Shape, double AckMs, int Batch, int Single, int Commits, long Changed, long Unchanged, long Watermarks)>();
        var owner = new Tenant { Id = Guid.NewGuid(), Name = "attribute-probe" };
        var ids = Enumerable.Range(0, devices).Select(_ => Guid.NewGuid()).ToArray();
        db.Tenant.Add(owner);
        db.Device.AddRange(ids.Select(id => new Device { Id = id, Name = $"device-{id:N}", TenantId = owner.Id }));
        await db.SaveChangesAsync(token);

        var rules = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null!,
            provider.GetRequiredService<IEasyCachingProviderFactory>());
        var options = provider.GetRequiredService<EventBusOption>();
        options.ConfigureTelemetryRuleCheck(rules.RunRules, rules.HasNoTelemetryRulesAsync,
            messages => rules.SelectTelemetryRuleMessagesAsync(messages), rules.HasNoAttributeRulesAsync);
        options.RunRules += rules.RunRules;
        var mq = provider.GetRequiredService<SndbMqClient>();
        if (await mq.EnsureConsumerGroupAsync(Attribute, "iotsharp", token) != 0)
            throw new InvalidOperationException("合成属性队列必须从零开始。");
        var worker = provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>().Single();
        await worker.StartAsync(token);
        try
        {
            int rounds = measured ? 1 + 3 * profile.Cycles : 2;
            for (int round = 0; round < rounds; round++)
            {
                token.ThrowIfCancellationRequested();
                int phase = measured ? round % 3 : 0;
                string Value(Guid id, int index)
                    => $"{(measured ? round / 3 : round)}-{id:N}-{index}{(phase == 2 && index == 0 ? "-delta" : "")}";
                var stamp = new DateTime(2026, 12, 10, 1, 0, round, DateTimeKind.Utc);
                var entries = ids.Select(id => new SndbMqPublishEntry(JsonSerializer.SerializeToUtf8Bytes(new PlayloadData
                {
                    DeviceId = id, ts = stamp, DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.AttributeData,
                    MsgBody = Enumerable.Range(0, keys).ToDictionary(i => $"key{i}", i => (object)Value(id, i))
                }))).ToArray();
                var done = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var decisions = new Dictionary<string, long>(StringComparer.Ordinal);
                var timings = new Dictionary<string, List<double>>
                {
                    ["attribute.pre_read"] = [], ["attribute.save_changes"] = [], ["attribute.batch.save"] = []
                };
                using var listener = new MeterListener();
                listener.InstrumentPublished = (instrument, source) =>
                {
                    if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                        && (instrument.Name is "delivery.messages" or "attribute.fields" or "attribute.watermark.fields"
                            || timings.ContainsKey(instrument.Name)))
                        source.EnableMeasurementEvents(instrument);
                };
                listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => timings[instrument.Name].Add(value));
                listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
                {
                    if (instrument.Name != "delivery.messages")
                    {
                        string key = tags.Length == 0 ? "watermark" : (string)tags[0].Value!;
                        decisions[key] = decisions.GetValueOrDefault(key) + count;
                        return;
                    }
                    if (tags.Length != 2 || tags[0].Value is not "attribute-data") return;
                    if (tags[1].Value is "completed" && count == devices)
                        done.TrySetResult(Stopwatch.GetTimestamp());
                    else
                        done.TrySetException(new InvalidOperationException("属性批未获得整批正常确认。"));
                });
                listener.Start();
                proxy.Events.Clear();
                var begin = Stopwatch.GetTimestamp();
                var offsets = await mq.PublishManyAsync(Attribute, entries, token);
                if (offsets.Count != devices || offsets.Where((offset, i) => offset != round * devices + i).Any())
                    throw new InvalidOperationException("合成属性位点不连续。");
                var completed = await done.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                double ackMs = Stopwatch.GetElapsedTime(begin, completed).TotalMilliseconds;

                // 只统计本轮事务中的真实请求。显式事务内的预读也会计入单次 SQL。
                var requests = proxy.Events.Where(e => e.Path.Contains("/transactions/", StringComparison.Ordinal)).ToArray();
                int batches = requests.Count(e => e.Path.EndsWith("/sql/batch", StringComparison.Ordinal));
                int single = requests.Count(e => e.Path.EndsWith("/sql", StringComparison.Ordinal));
                int commits = requests.Count(e => e.Path.EndsWith("/commit", StringComparison.Ordinal));
                var stats = await mq.GetStatsAsync(Attribute, token);
                var rows = (await db.AttributeLatest.AsNoTracking().ToListAsync(token))
                    .ToDictionary(row => (row.DeviceId, row.KeyName));
                if (stats.NextOffset != (round + 1) * devices || stats.ConsumerOffsets["iotsharp"] != stats.NextOffset
                    || rows.Count != devices * keys || ids.Any(id => Enumerable.Range(0, keys).Any(i =>
                        !rows.TryGetValue((id, $"key{i}"), out var row) || row.DateTime != stamp
                        || row.Value_String != Value(id, i))))
                    throw new InvalidOperationException("属性确认位点或跨设备同名键回读不符。");
                if (measured)
                {
                    int unchanged = phase == 1 ? devices * keys : phase == 2 ? devices * (keys - 1) : 0;
                    int changed = round == 0 ? 0 : devices * keys - unchanged;
                    int watermarks = profile.Watermarks ? unchanged : 0;
                    if (decisions.GetValueOrDefault("inserted") != (round == 0 ? devices * keys : 0)
                        || decisions.GetValueOrDefault("unchanged") != unchanged || decisions.GetValueOrDefault("changed") != changed
                        || decisions.GetValueOrDefault("older") != 0 || decisions.GetValueOrDefault("watermark") != watermarks
                        || timings.Values.Any(values => values.Count != 1) || commits != 1 || ackMs <= 0
                        || requests.Any(e => e.Status is < 200 or >= 300 || e.ResponseDropped))
                        throw new InvalidOperationException($"属性样本 {round} 的字段决定、事务或确认不符。"
                            + $" changed={decisions.GetValueOrDefault("changed")} unchanged={decisions.GetValueOrDefault("unchanged")}"
                            + $" watermark={decisions.GetValueOrDefault("watermark")} commits={commits}");
                    if (round > 0)
                        samples.Add((phase switch { 1 => "same", 2 => "one-change", _ => "all-change" },
                            ackMs, batches, single, commits, changed, unchanged, watermarks));
                    continue;
                }
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mode, round, devices, keys, maxBatch, verified = rows.Count, confirmed = stats.NextOffset,
                    batches, single, commits, timings
                }));
                if (timings.Values.Any(samples => samples.Count != 1) || commits != 1 || single != 0
                    || batches != (devices * keys + maxBatch - 1) / maxBatch
                    || requests.Any(e => e.Status is < 200 or >= 300 || e.ResponseDropped))
                    throw new InvalidOperationException("属性预读、保存或事务批次不符。");
            }
            foreach (var shape in samples.GroupBy(sample => sample.Shape))
            {
                token.ThrowIfCancellationRequested();
                double[] ms = shape.Select(s => s.AckMs).Order().ToArray();
                int confirmed = shape.Count() * devices;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mode, shape = shape.Key, devices, keys, maxBatch, rounds = shape.Count(), confirmed,
                    fieldsVerified = confirmed * keys, sqlBatches = shape.Sum(s => s.Batch), sqlSingle = shape.Sum(s => s.Single),
                    commits = shape.Sum(s => s.Commits), changed = shape.Sum(s => s.Changed), unchanged = shape.Sum(s => s.Unchanged),
                    watermarks = shape.Sum(s => s.Watermarks), publishToAckMs = ms,
                    messagesPerSecond = 1000d * confirmed / ms.Sum(), fieldsPerSecond = 1000d * confirmed * keys / ms.Sum()
                }));
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        return 0;
    }
}
