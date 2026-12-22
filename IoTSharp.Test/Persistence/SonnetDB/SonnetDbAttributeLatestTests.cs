#nullable enable

using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.EventBus;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SonnetDB.EntityFrameworkCore.Extensions;
using SonnetDB.Data;
using SonnetDB.Tables;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>使用独立嵌入库验证属性预读的跟踪范围及队列补报时的最新值。</summary>
public sealed class SonnetDbAttributeLatestTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("iotsharp-attributes-").FullName;

    /// <summary>同名的其他设备属性、未上报的键均不应进入本次更新的跟踪集合。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparingData_TracksOnlyRequestedKeys(bool multiple)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var services = CreateServices();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var id = Guid.NewGuid();
        await db.SaveAsync<AttributeLatest>(new() { ["a"] = 1, ["b"] = 2, ["c"] = 3 }, id, DataSide.ClientSide);
        await db.SaveAsync<AttributeLatest>(new() { ["a"] = 5 }, Guid.NewGuid(), DataSide.ClientSide);
        db.ChangeTracker.Clear();

        var input = new Dictionary<string, object> { ["a"] = 10 };
        if (multiple)
            input.Add("b", 20);
        Assert.Empty(db.PreparingData<AttributeLatest>(input, id, DataSide.ClientSide));
        var tracked = db.AttributeLatest.Local.ToArray();
        Assert.Equal(input.Count, tracked.Length);
        Assert.All(tracked, row =>
        {
            Assert.Equal(id, row.DeviceId);
            Assert.Contains(row.KeyName, input.Keys);
        });
        input["a"] = 12;
        Assert.Empty(db.PreparingData<AttributeLatest>(input, id, DataSide.ClientSide));
        Assert.Equal(12L, tracked.Single(row => row.KeyName == "a").Value_Long);
        Assert.Equal(input.Count, await db.SaveChangesAsync(timeout.Token));
    }

    /// <summary>旧消息只补齐缺失键，原始事件继续送规则。同一时刻的消息依队列顺序处理。</summary>
    [Fact]
    public async Task OrderedAttribute_LateArrivalKeepsNewerValueAndStillRunsRules()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var services = CreateServices();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var device = new Device { Name = "attribute-replay" };
        db.Device.Add(device);
        await db.SaveChangesAsync(timeout.Token);
        var calls = 0;
        var subscriber = new EventBusSubscriber(NullLogger.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), null!,
            services.GetRequiredService<IEasyCachingProviderFactory>(), new EventBusOption
            {
                AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory },
                RunRules = (_, _, _) => { calls++; return Task.CompletedTask; }
            });
        var latest = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        using var ordered = SonnetDbWriteRecovery.Enable();
        Task Send(DateTime at, Dictionary<string, object> values) =>
            subscriber.StoreAttributeData(new PlayloadData
            {
                DeviceId = device.Id,
                DataSide = DataSide.ClientSide,
                DataCatalog = DataCatalog.AttributeData,
                ts = at,
                MsgBody = values
            }).WaitAsync(timeout.Token);

        await Send(latest, new() { ["a"] = 10 });
        await Send(latest.AddMinutes(-1).ToLocalTime(), new() { ["a"] = 1, ["b"] = 2 });
        var rows = await db.AttributeLatest.AsNoTracking().ToDictionaryAsync(row => row.KeyName, timeout.Token);
        Assert.Equal(10L, rows["a"].Value_Long);
        Assert.Equal(latest, rows["a"].DateTime);
        Assert.Equal(2L, rows["b"].Value_Long);
        Assert.Equal(latest.AddMinutes(-1), rows["b"].DateTime);

        await Send(latest, new() { ["a"] = 11 });
        Assert.Equal(11L, (await db.AttributeLatest.AsNoTracking().SingleAsync(x => x.KeyName == "a", timeout.Token)).Value_Long);
        Assert.Equal(3, calls);
    }

    /// <summary>只合并同租户、无规则、不同设备的有效消息。任何未写入的失败都不能泄漏已准备的跟踪实体。</summary>
    [Fact]
    public async Task OrderedAttribute_BatchPreservesLatestAndRejectsUnsafeGroups()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var services = CreateServices();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        db.Tenant.AddRange(new Tenant { Id = tenant, Name = "attribute-owner" },
            new Tenant { Id = otherTenant, Name = "other-owner" });
        var devices = Enumerable.Range(0, 17).Select(i => new Device
            { Id = Guid.NewGuid(), Name = $"source-{i}", TenantId = i < 16 ? tenant : otherTenant }).ToArray();
        db.Device.AddRange(devices);
        await db.SaveChangesAsync(timeout.Token);
        bool allowed = true;
        var options = new EventBusOption { AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory } };
        EventBusOption.RunRulesEventHander builtin = (_, _, _) => throw new InvalidOperationException();
        options.ConfigureTelemetryRuleCheck(builtin, _ => Task.FromResult(false),
            batch => Task.FromResult((batch, "all")), _ => Task.FromResult(allowed));
        options.RunRules += builtin;
        var subscriber = new EventBusSubscriber(NullLogger.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            null!, services.GetRequiredService<IEasyCachingProviderFactory>(), options);
        var stamp = DateTime.UtcNow;
        PlayloadData Item(int i, int value, string key = "revision") => new()
        {
            DeviceId = devices[i].Id, DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide,
            ts = stamp, MsgBody = new() { [key] = value }
        };
        var batch = Enumerable.Range(0, 16).Select(i => Item(i, i)).ToArray();
        using var measurements = new MeterListener();
        int samples = 0;
        measurements.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing" && instrument.Name == "attribute.batch.save")
                listener.EnableMeasurementEvents(instrument);
        };
        measurements.SetMeasurementEventCallback<double>((_, elapsed, _, _) =>
        {
            if (elapsed > 0)
                Interlocked.Increment(ref samples);
        });
        measurements.Start();
        Assert.False(await subscriber.TryStoreAttributesAsync(batch));
        using var ordered = SonnetDbWriteRecovery.Enable(timeout.Token);
        Assert.False(await subscriber.TryStoreAttributesAsync([batch[0], batch[0]]));
        Assert.False(await subscriber.TryStoreAttributesAsync([batch[0], Item(16, 1)]));
        Assert.False(await subscriber.TryStoreAttributesAsync([batch[0], Item(1, 1, Constants._EdgeCollectionConfig)]));
        Assert.False(await subscriber.TryStoreAttributesAsync([.. batch, Item(16, 1)]));
        allowed = false;
        Assert.False(await subscriber.TryStoreAttributesAsync(batch));
        Assert.Empty(await db.AttributeLatest.AsNoTracking().ToArrayAsync(timeout.Token));
        Assert.Equal(0, samples);
        allowed = true;
        Assert.True(await subscriber.TryStoreAttributesAsync(batch));
        var late = Item(0, 70);
        late.ts = stamp.AddMinutes(-1);
        Assert.True(await subscriber.TryStoreAttributesAsync([late, Item(1, 99)]));
        options.RunRules += (_, _, _) => Task.CompletedTask;
        Assert.False(await subscriber.TryStoreAttributesAsync(batch));
        var rows = await db.AttributeLatest.AsNoTracking().ToDictionaryAsync(r => r.DeviceId, timeout.Token);
        Assert.Equal(16, rows.Count);
        Assert.Equal(0L, rows[devices[0].Id].Value_Long);
        Assert.Equal(99L, rows[devices[1].Id].Value_Long);
        Assert.Equal(2, samples);
    }

    /// <summary>
    /// 同名键按设备隔离。候选行数刚好达到预算时仍合并，超出时重新逐设备预读，始终只保存一次。
    /// </summary>
    [Theory]
    [InlineData(2, 2, false, 1)]
    [InlineData(8, 4, false, 1)]
    [InlineData(8, 5, false, 9)]
    [InlineData(8, 2, true, 2)]
    public async Task OrderedAttribute_MultiKeyReadIsBoundedAndPreservesDeviceValues(
        int count, int existingKeys, bool includeSingleKey, int expectedReads)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var services = CreateServices();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var tenant = new Tenant { Id = Guid.NewGuid(), Name = "multi-key-tenant" };
        db.Tenant.Add(tenant);
        // 最后一台设备只作为对照，不参与本批。
        var devices = Enumerable.Range(0, count + 1).Select(i => new Device
            { Id = Guid.NewGuid(), Name = $"multi-key-{i}", TenantId = tenant.Id }).ToArray();
        db.Device.AddRange(devices);
        var stamp = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        db.AttributeLatest.AddRange(devices.SelectMany((device, i) =>
            Enumerable.Range(0, existingKeys).Select(k => new AttributeLatest
            {
                Catalog = DataCatalog.AttributeLatest, DeviceId = device.Id,
                KeyName = k == 0 ? "shared" : $"keep-{k}", Value_Long = i,
                DateTime = stamp, DataSide = DataSide.ClientSide, Type = DataType.Long
            })));
        await db.SaveChangesAsync(timeout.Token);
        var options = new EventBusOption { AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory } };
        EventBusOption.RunRulesEventHander builtin = (_, _, _) => throw new InvalidOperationException();
        options.ConfigureTelemetryRuleCheck(builtin, _ => Task.FromResult(false),
            batch => Task.FromResult((batch, "all")), _ => Task.FromResult(true));
        options.RunRules += builtin;
        var subscriber = new EventBusSubscriber(NullLogger.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            null!, services.GetRequiredService<IEasyCachingProviderFactory>(), options);
        var batch = devices.Take(count).Select((device, i) => new PlayloadData
        {
            DeviceId = device.Id, DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide,
            ts = i == 0 ? stamp.AddMinutes(-1) : stamp,
            MsgBody = new() { ["shared"] = 100 + i, ["backfill"] = 200 + i }
        }).ToArray();
        if (includeSingleKey)
            batch[^1].MsgBody.Remove("backfill");

        using var measurements = new MeterListener();
        int reads = 0, saves = 0;
        measurements.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name is "attribute.batch.save" or "attribute.pre_read" or "attribute.save_changes")
                listener.EnableMeasurementEvents(instrument);
        };
        measurements.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            if (instrument.Name == "attribute.pre_read")
                Interlocked.Increment(ref reads);
            if (instrument.Name == "attribute.save_changes")
                Interlocked.Increment(ref saves);
        });
        measurements.Start();
        using var ordered = SonnetDbWriteRecovery.Enable(timeout.Token);
        Assert.True(await subscriber.TryStoreAttributesAsync(batch));
        Assert.Equal(expectedReads, reads);
        Assert.Equal(1, saves);

        var rows = (await db.AttributeLatest.AsNoTracking().ToListAsync(timeout.Token))
            .ToDictionary(row => (row.DeviceId, row.KeyName));
        Assert.Equal(devices.Length * existingKeys + count - (includeSingleKey ? 1 : 0), rows.Count);
        Assert.Equal((long)count, rows[(devices[^1].Id, "shared")].Value_Long);
        for (int i = 0; i < count; i++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var id = devices[i].Id;
            Assert.Equal(i == 0 ? 0L : 100L + i, rows[(id, "shared")].Value_Long);
            Assert.Equal((long)i, rows[(id, "keep-1")].Value_Long);
            if (includeSingleKey && i == count - 1)
                continue;
            Assert.Equal(200L + i, rows[(id, "backfill")].Value_Long);
            Assert.Equal(batch[i].ts, rows[(id, "backfill")].DateTime);
        }
    }

    /// <summary>属性专用上下文不改变常规池的批量和对象身份，保留调用方显式指定的上限。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(32)]
    public void AttributeBatchContext_UsesSeparateOptionsAndRespectsExplicitLimit(int? configured)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContextPool<ApplicationDbContext>(options =>
            options.UseSonnetDB($"Data Source={Path.Combine(_root, "db")}", db =>
            {
                if (configured.HasValue)
                    db.MaxBatchSize(configured.Value);
            }));
        services.AddSonnetDbAttributeBatchContext();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var regular = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var writes = scope.ServiceProvider.GetRequiredKeyedService<ApplicationDbContext>(typeof(AttributeLatest));
        Assert.NotSame(regular, writes);
        Assert.Equal(configured ?? 256, RelationalOptionsExtension.Extract(writes.GetService<IDbContextOptions>()).MaxBatchSize);
        Assert.Equal(configured, RelationalOptionsExtension.Extract(regular.GetService<IDbContextOptions>()).MaxBatchSize);
    }

    /// <summary>覆盖真实嵌入库上的条件更新、设备隔离、同值上报时间、变更类型和晚到保护。</summary>
    [Theory]
    [InlineData(false, 2, 3, false)]
    [InlineData(true, 2, 3, false)]
    [InlineData(true, 8, 43, false)]
    [InlineData(true, 2, 3, true)]
    public async Task OrderedAttribute_WatermarksPreservePerKeyTimestamps(bool enabled, int count, int keyCount, bool miss)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var services = CreateServices(enabled, miss);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var tenant = new Tenant { Id = Guid.NewGuid(), Name = "attribute-watermarks" };
        db.Tenant.Add(tenant);
        var devices = Enumerable.Range(0, count).Select(i => new Device
            { Id = Guid.NewGuid(), Name = $"device-{i}", TenantId = tenant.Id }).ToArray();
        db.Device.AddRange(devices);
        await db.SaveChangesAsync(timeout.Token);

        var options = new EventBusOption { AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory } };
        EventBusOption.RunRulesEventHander builtin = (_, _, _) => throw new InvalidOperationException();
        options.ConfigureTelemetryRuleCheck(builtin, _ => Task.FromResult(false),
            batch => Task.FromResult((batch, "all")), _ => Task.FromResult(true));
        options.RunRules += builtin;
        var subscriber = new EventBusSubscriber(NullLogger.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            null!, services.GetRequiredService<IEasyCachingProviderFactory>(), options);
        var stamp = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        const string specialKey = "ver'\":{0}";
        PlayloadData[] Batch(int minute) => devices.Select((device, i) => new PlayloadData
        {
            DeviceId = device.Id, DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide,
            ts = stamp.AddMinutes(minute).AddMilliseconds(i),
            MsgBody = Enumerable.Range(0, keyCount).ToDictionary(k => k == 0 ? specialKey : $"key-{k}", k => (object)$"same-{i}-{k}")
        }).ToArray();

        var totals = new Dictionary<string, long>();
        using var listener = new MeterListener();
        var local = new AsyncLocal<bool> { Value = true };
        listener.InstrumentPublished = (instrument, meter) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name is "attribute.fields" or "attribute.watermark.fields")
                meter.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (!local.Value)
                return;
            var key = instrument.Name == "attribute.fields" ? (string)tags[0].Value! : "watermarks";
            totals[key] = totals.GetValueOrDefault(key) + value;
        });
        listener.Start();
        using var ordered = SonnetDbWriteRecovery.Enable(timeout.Token);
        Assert.True(await subscriber.TryStoreAttributesAsync(Batch(0)));
        var report = Batch(2);
        report[0].MsgBody.Remove("key-1");
        report[1].MsgBody["key-2"] = 123;
        if (miss)
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => subscriber.TryStoreAttributesAsync(report));
            var untouched = await db.AttributeLatest.AsNoTracking().ToListAsync(timeout.Token);
            Assert.Equal(count * keyCount, untouched.Count);
            Assert.All(untouched, row =>
            {
                Assert.Equal(stamp.AddMilliseconds(row.DeviceId == devices[0].Id ? 0 : 1), row.DateTime);
                Assert.Equal(DataType.String, row.Type);
            });
            Assert.Single(totals);
            Assert.Equal((long)count * keyCount, totals["inserted"]);
            return;
        }
        Assert.True(await subscriber.TryStoreAttributesAsync(report));
        Assert.Equal((long)count * keyCount, totals["inserted"]);
        Assert.Equal(1L, totals["changed"]);
        Assert.Equal((long)count * keyCount - 2, totals["unchanged"]);
        Assert.Equal(enabled ? totals["unchanged"] : 0L, totals.GetValueOrDefault("watermarks"));

        var old = Batch(1);
        old[0].MsgBody[specialKey] = "late";
        old[0].MsgBody["key-1"] = "missing-on-last-report";
        Assert.True(await subscriber.TryStoreAttributesAsync(old));
        Assert.Equal((long)count * keyCount - 1, totals["older"]);
        var rows = (await db.AttributeLatest.AsNoTracking().ToListAsync(timeout.Token))
            .ToDictionary(row => (row.DeviceId, row.KeyName));
        Assert.Equal(count * keyCount, rows.Count);
        Assert.Equal("same-0-0", rows[(devices[0].Id, specialKey)].Value_String);
        Assert.Equal(report[0].ts, rows[(devices[0].Id, specialKey)].DateTime);
        Assert.Equal(report[1].ts, rows[(devices[1].Id, specialKey)].DateTime);
        Assert.Equal("missing-on-last-report", rows[(devices[0].Id, "key-1")].Value_String);
        Assert.Equal(old[0].ts, rows[(devices[0].Id, "key-1")].DateTime);
        Assert.Equal(DataType.Long, rows[(devices[1].Id, "key-2")].Type);
        Assert.Equal(123L, rows[(devices[1].Id, "key-2")].Value_Long);
    }

    /// <summary>批量参数损坏时拒绝启动，属性专用上限不改变主业务上下文。</summary>
    [Theory]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(256)]
    public void AttributeBatchContext_ConfiguredCapacityIsIsolated(int size)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB($"Data Source={Path.Combine(_root, "db")}"));
        Assert.Throws<ArgumentOutOfRangeException>(() => services.AddSonnetDbAttributeBatchContext(257, true));
        services.AddSonnetDbAttributeBatchContext(size, false);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var regular = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var writes = scope.ServiceProvider.GetRequiredKeyedService<ApplicationDbContext>(typeof(AttributeLatest));
        Assert.Equal(size, RelationalOptionsExtension.Extract(writes.GetService<IDbContextOptions>()).MaxBatchSize);
        Assert.Null(RelationalOptionsExtension.Extract(regular.GetService<IDbContextOptions>()).MaxBatchSize);
        Assert.Null(scope.ServiceProvider.GetService<IQueuedAttributeWatermarkWriter>());
    }

    /// <summary>模拟已写一部分行，随后发现预读和更新行数不符，检查调用方回滚整个事务。</summary>
    private sealed class PartialWatermarkWriter : IQueuedAttributeWatermarkWriter
    {
        public async Task<int> UpdateAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeWatermark> rows,
            CancellationToken token)
        {
            var first = rows[0];
            var row = await context.AttributeLatest.SingleAsync(x => x.DeviceId == first.DeviceId && x.KeyName == first.KeyName, token);
            row.DateTime = first.ReportedUtc;
            Assert.True(await context.SaveChangesAsync(token) > 0);
            return 1;
        }
    }

    private sealed class BackoffClock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public long Ticks { get; set; }
        public override long GetTimestamp() => Ticks;
    }

    /// <summary>通过第二个真实连接在提交前改写同表。只把引擎实际抛出的冲突转成远程端点的 400 合同。</summary>
    private sealed class CompetingWriter : DbTransactionInterceptor
    {
        public Func<int, CancellationToken, Task>? WriteAsync { get; set; }
        public int Attempts { get; private set; }
        public int Rejected { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (transaction.IsolationLevel != System.Data.IsolationLevel.Serializable || WriteAsync == null || ++Attempts > 2)
                return result;
            await WriteAsync(Attempts, cancellationToken);
            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (TableConstraintException ex) when (ex.ErrorCode == "table_serialization_conflict")
            {
                Rejected++;
                throw new SndbServerException(ex.ErrorCode, "synthetic remote rollback", System.Net.HttpStatusCode.BadRequest);
            }
            throw new InvalidOperationException("并发写入未触发预期的表版本冲突。");
        }
    }

    /// <summary>引擎明确回滚后新上下文必须重读并保留外部更新。两次冲突后限时绕开集合更新。</summary>
    [Fact]
    public async Task OrderedAttribute_ConflictsRecheckAndPreserveNewerValueDuringBoundedBackoff()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        var clock = new BackoffClock();
        var race = new CompetingWriter();
        await using var services = CreateServices(true, interceptor: race, clock: clock);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var owner = new Tenant { Id = Guid.NewGuid(), Name = "attribute-conflict" };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        db.Tenant.Add(owner);
        db.Device.AddRange(new Device { Id = first, Name = "first", TenantId = owner.Id },
            new Device { Id = second, Name = "second", TenantId = owner.Id });
        var initial = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var competing = new AttributeLatest
        {
            DeviceId = first, Catalog = DataCatalog.AttributeLatest, DataSide = DataSide.ClientSide,
            KeyName = "race", Value_Long = 1, Type = DataType.Long, DateTime = initial
        };
        db.AttributeLatest.Add(competing);
        await db.SaveChangesAsync(token);
        race.WriteAsync = async (attempt, stop) =>
        {
            competing.Value_Long = 100 + attempt;
            competing.DateTime = initial.AddMinutes(10 + attempt);
            Assert.Equal(1, await db.SaveChangesAsync(stop));
        };
        int checks = 0;
        var options = new EventBusOption { AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory } };
        EventBusOption.RunRulesEventHander builtin = (_, _, _) => throw new InvalidOperationException();
        options.ConfigureTelemetryRuleCheck(builtin, _ => Task.FromResult(false),
            batch => Task.FromResult((batch, "all")), _ => { checks++; return Task.FromResult(true); });
        options.RunRules += builtin;
        var subscriber = new EventBusSubscriber(NullLogger.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            null!, services.GetRequiredService<IEasyCachingProviderFactory>(), options);
        Task<bool> Send(int minute) => subscriber.TryStoreAttributesAsync([new PlayloadData
        {
            DeviceId = first, DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide,
            ts = initial.AddMinutes(minute), MsgBody = new() { ["race"] = 1, ["fixed"] = "A" }
        }, new PlayloadData
        {
            DeviceId = second, DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide,
            ts = initial.AddMinutes(minute), MsgBody = new() { ["state"] = minute, ["fixed"] = "B" }
        }]);
        using var ordered = SonnetDbWriteRecovery.Enable(token);
        Assert.True(await Send(1));
        Assert.True(await Send(2));
        Assert.Equal(2, race.Rejected);
        Assert.Equal(4, checks);
        clock.Ticks = TimeSpan.FromSeconds(30).Ticks - 1;
        Assert.True(await Send(3));
        Assert.Equal(2, race.Attempts);
        clock.Ticks++;
        Assert.True(await Send(4));
        Assert.Equal(3, race.Attempts);
        Assert.Equal(6, checks);
        var values = (await db.AttributeLatest.AsNoTracking().ToListAsync(token))
            .ToDictionary(row => (row.DeviceId, row.KeyName));
        Assert.Equal(4, values.Count);
        Assert.Equal(102L, values[(first, "race")].Value_Long);
        Assert.Equal(initial.AddMinutes(12), values[(first, "race")].DateTime);
        Assert.Equal(initial.AddMinutes(4), values[(first, "fixed")].DateTime);
        Assert.Equal(4L, values[(second, "state")].Value_Long);
    }

    /// <summary>建立隔离的嵌入数据库和规则调用所需的本地缓存。</summary>
    private ServiceProvider CreateServices(bool watermarkBatchEnabled = false, bool miss = false,
        DbTransactionInterceptor? interceptor = null, TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        if (clock != null)
            services.AddSingleton(clock);
        services.AddDbContext<ApplicationDbContext>(options =>
        {
            options.UseSonnetDB($"Data Source={Path.Combine(_root, "db")}");
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        services.AddSonnetDbAttributeBatchContext(256, watermarkBatchEnabled);
        if (miss)
            services.AddSingleton<IQueuedAttributeWatermarkWriter>(new PartialWatermarkWriter());
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>仅清理本例创建的独占临时目录。</summary>
    public void Dispose()
    {
        var root = new DirectoryInfo(_root);
        if (root.Exists && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            && root.Name.StartsWith("iotsharp-attributes-", StringComparison.Ordinal)
            && root.LinkTarget == null)
            root.Delete(recursive: true);
    }
}
