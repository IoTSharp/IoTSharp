#nullable enable

using System;
using System.Collections.Generic;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SonnetDB.EntityFrameworkCore.Extensions;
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

    /// <summary>建立隔离的嵌入数据库和规则调用所需的本地缓存。</summary>
    private ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB($"Data Source={Path.Combine(_root, "db")}"));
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
