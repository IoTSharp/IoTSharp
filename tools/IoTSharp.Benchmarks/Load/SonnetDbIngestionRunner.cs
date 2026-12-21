#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using IoTSharp.Services;
using IoTSharp.SonnetDb.Contracts;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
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
        if (args[2].StartsWith("telemetry-receipt", StringComparison.Ordinal)
            && (!Guid.TryParseExact(Environment.GetEnvironmentVariable("IOTSHARP_INGEST_TEST_ID"), "N", out runId)
                || runId == Guid.Empty || runId == secret || runId == readOnly))
            return 2;
        string database = $"ingest_{runId:N}";
        string Connection(string url) => $"Data Source=sonnetdb+{url}/{database};Token={secret:N};Timeout=12;Protocol=rest";
        var direct = Connection(endpoint);
        if (args[2].StartsWith("telemetry-", StringComparison.Ordinal))
            return await TelemetryCatchupProbe.RunAsync(direct, Telemetry, args[2], token);
        bool attributes = args[2].StartsWith("attribute-", StringComparison.Ordinal);
        int devices = args[2] == "attribute-smoke" ? 2 : 8;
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
            services.Configure<SonnetMqEventBusOptions>(o => o.PullBatchSize = o.AttributeWriteBatchSize = devices);
        }
        else
            services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB(Connection(proxy.BaseUrl)));
        if (attributes && args[2] != "attribute-default")
            services.AddSonnetDbAttributeBatchContext();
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
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        if (attributes)
            return await VerifyAttributeBatchesAsync(provider, db, settings, proxy, args[2], devices, token);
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

    /// <summary>在真队列和空规则库中分别确认插入、更新，核对同租户各设备的全部同名键及事务请求。</summary>
    private static async Task<int> VerifyAttributeBatchesAsync(IServiceProvider provider, ApplicationDbContext db,
        AppSettings settings, FaultProxy proxy, string mode, int devices, CancellationToken token)
    {
        int keys = mode == "attribute-smoke" ? 2 : 43;
        int maxBatch = mode == "attribute-default" ? 64 : 256;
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
            for (int round = 0; round < 2; round++)
            {
                token.ThrowIfCancellationRequested();
                var stamp = new DateTime(2026, 12, 10, 1, 0, round, DateTimeKind.Utc);
                var entries = ids.Select(id => new SndbMqPublishEntry(JsonSerializer.SerializeToUtf8Bytes(new PlayloadData
                {
                    DeviceId = id, ts = stamp, DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.AttributeData,
                    MsgBody = Enumerable.Range(0, keys).ToDictionary(i => $"key{i}", i => (object)$"{round}-{id:N}-{i}")
                }))).ToArray();
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var timings = new Dictionary<string, List<double>>
                {
                    ["attribute.pre_read"] = [], ["attribute.save_changes"] = [], ["attribute.batch.save"] = []
                };
                using var listener = new MeterListener();
                listener.InstrumentPublished = (instrument, source) =>
                {
                    if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                        && (instrument.Name == "delivery.messages" || timings.ContainsKey(instrument.Name)))
                        source.EnableMeasurementEvents(instrument);
                };
                listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => timings[instrument.Name].Add(value));
                listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
                {
                    if (tags.Length != 2 || tags[0].Value is not "attribute-data") return;
                    if (tags[1].Value is "completed" && count == devices)
                        done.TrySetResult();
                    else
                        done.TrySetException(new InvalidOperationException("属性批未获得整批正常确认。"));
                });
                listener.Start();
                proxy.Events.Clear();
                var offsets = await mq.PublishManyAsync(Attribute, entries, token);
                if (offsets.Count != devices || offsets.Where((offset, i) => offset != round * devices + i).Any())
                    throw new InvalidOperationException("合成属性位点不连续。");
                await done.Task.WaitAsync(TimeSpan.FromSeconds(30), token);

                // 只统计本轮事务中的真实请求，排除建表、设备准备、预读和确认后的核验查询。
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
                        || row.Value_String != $"{round}-{id:N}-{i}")))
                    throw new InvalidOperationException("属性确认位点或跨设备同名键回读不符。");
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
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await worker.StopAsync(stop.Token);
        }
        return 0;
    }
}
