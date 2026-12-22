#nullable enable
using System;
using System.Collections.Generic;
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

/// <summary>经实际订阅和独立的嵌入数据库核验属性缓存、外部修改、乱序、规则及失败恢复。</summary>
public sealed class SonnetDbAttributeDeltaCacheTests : IDisposable
{
    private static readonly DateTime Epoch = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("iotsharp-delta-cache-");
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Clock _clock = new();
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(40));
    private CancellationToken Stop => _deadline.Token;
    private bool _hasRules;
    private int _callbacks;

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    /// <summary>保留实际 EF 差量保存，只在指定位置模拟一次故障。</summary>
    private sealed class Probe(IQueuedAttributeDeltaWriter inner) : IQueuedAttributeDeltaWriter
    {
        public List<int> Sizes { get; } = [];
        public string? Fault { get; set; }

        public async Task<int> UpsertAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeDelta> rows,
            CancellationToken token)
        {
            Sizes.Add(rows.Count);
            var fault = Fault;
            Fault = null;
            if (fault == "before")
                throw new IOException("synthetic pre-write failure");
            int count = await inner.UpsertAsync(context, rows, token);
            if (fault == "after")
                throw new IOException("synthetic lost commit response");
            return count;
        }
    }

    private ServiceProvider Open(int capacity = 1024)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB($"Data Source={Path.Combine(_root.FullName, "db")}"));
        services.AddSonnetDbAttributeBatchContext(128, false);
        services.AddSonnetDbAttributeDeltaWriter();
        var writer = (IQueuedAttributeDeltaWriter)services.Single(s => s.ServiceType == typeof(IQueuedAttributeDeltaWriter)).ImplementationInstance!;
        services.AddSingleton(new Probe(writer));
        services.AddSingleton<IQueuedAttributeDeltaWriter>(sp => sp.GetRequiredService<Probe>());
        services.AddSingleton(_ => new QueuedAttributeDeltaCache(Path.Combine(_root.FullName, "watermarks"), capacity, _clock));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task SeedAsync(ServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(Stop);
        db.Tenant.Add(new Tenant { Id = _tenant, Name = "cache-scope" });
        db.Device.AddRange(
            new Device { Id = _first, TenantId = _tenant, Name = "first" },
            new Device { Id = _second, TenantId = _tenant, Name = "second" });
        await db.SaveChangesAsync(Stop);
    }

    private EventBusSubscriber Subscriber(ServiceProvider provider)
    {
        var options = new EventBusOption { AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory } };
        EventBusOption.RunRulesEventHander run = (_, _, _) => { _callbacks++; return Task.CompletedTask; };
        options.ConfigureTelemetryRuleCheck(run, _ => Task.FromResult(false), batch => Task.FromResult((batch, "all")),
            _ => Task.FromResult(!_hasRules));
        options.RunRules += run;
        return new EventBusSubscriber(NullLogger.Instance, provider.GetRequiredService<IServiceScopeFactory>(),
            null!, provider.GetRequiredService<IEasyCachingProviderFactory>(), options);
    }

    private static PlayloadData Message(Guid device, int minute, params (string Key, object Value)[] fields)
        => new()
        {
            DeviceId = device, DataSide = DataSide.ClientSide, DataCatalog = DataCatalog.AttributeData,
            ts = Epoch.AddMinutes(minute), MsgBody = fields.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
        };

    private Task<bool> SendAsync(EventBusSubscriber subscriber, int minute, int value) =>
        subscriber.TryStoreAttributesAsync([
            Message(_first, minute, ("a", value)), Message(_second, minute, ("a", 2))
        ]);

    private async Task<AttributeLatest> CurrentAsync(ServiceProvider services, Guid device, string key)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.AttributeLatest.AsNoTracking().SingleAsync(x => x.DeviceId == device && x.KeyName == key, Stop);
    }

    /// <summary>部分同值上报只推进该键的时间，避免重启后补报覆盖。等时间戳仍由队列顺序决定。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(1024)]
    public async Task PartialSnapshot_PreservesWatermarksAcrossEvictionAndRestart(int capacity)
    {
        using var ordered = SonnetDbWriteRecovery.Enable(Stop);
        await using (var services = Open(capacity))
        {
            await SeedAsync(services);
            var subscriber = Subscriber(services);
            Assert.True(await subscriber.TryStoreAttributesAsync([
                Message(_first, 0, ("a", 1), ("b", 3)), Message(_second, 0, ("a", 2))
            ]));
            Assert.True(await SendAsync(subscriber, 10, 1));
            Assert.Equal(new[] { 3 }, services.GetRequiredService<Probe>().Sizes);
            Assert.Equal(Epoch, (await CurrentAsync(services, _first, "a")).DateTime);
        }

        await using var reopened = Open(capacity);
        var resumed = Subscriber(reopened);
        var changes = reopened.GetRequiredService<Probe>().Sizes;
        Assert.True(await resumed.TryStoreAttributesAsync([
            Message(_first, 5, ("a", 8), ("b", 4)), Message(_second, 5, ("a", 7))
        ]));
        Assert.Equal(new[] { 1 }, changes);
        Assert.Equal(1L, (await CurrentAsync(reopened, _first, "a")).Value_Long);
        Assert.Equal(2L, (await CurrentAsync(reopened, _second, "a")).Value_Long);
        Assert.Equal(4L, (await CurrentAsync(reopened, _first, "b")).Value_Long);
        Assert.True(await SendAsync(resumed, 10, 9));
        Assert.True(await SendAsync(resumed, 10, 10));
        Assert.Equal(new[] { 1, 1, 1 }, changes);
        var latest = await CurrentAsync(reopened, _first, "a");
        Assert.Equal(10L, latest.Value_Long);
        Assert.Equal(Epoch.AddMinutes(10), latest.DateTime);
    }

    /// <summary>模拟 API 的普通 EF 保存立即失效。绕过跟踪器的外部变化在缓存过期时重新读取。</summary>
    [Fact]
    public async Task ExternalApiChanges_InvalidateLocalEntriesAndExpiredValuesAreRefetched()
    {
        using var ordered = SonnetDbWriteRecovery.Enable(Stop);
        await using var services = Open();
        await SeedAsync(services);
        var subscriber = Subscriber(services);
        Assert.True(await SendAsync(subscriber, 0, 1));
        using (var other = services.CreateScope())
        {
            var db = other.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.AttributeLatest.SingleAsync(x => x.DeviceId == _first && x.KeyName == "a", Stop);
            row.Value_Long = 7;
            row.DateTime = Epoch.AddMinutes(1);
            Assert.Equal(1, await db.SaveChangesAsync(Stop));
        }
        Assert.True(await SendAsync(subscriber, 2, 1));
        Assert.Equal(1L, (await CurrentAsync(services, _first, "a")).Value_Long);
        using (var other = services.CreateScope())
        {
            var db = other.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stamp = Epoch.AddMinutes(3);
            Assert.Equal(1, await db.AttributeLatest.Where(x => x.DeviceId == _first && x.KeyName == "a")
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DateTime, stamp)
                    .SetProperty(x => x.Value_Long, (long?)8L), Stop));
        }
        _clock.Ticks = TimeSpan.FromMinutes(5).Ticks;
        Assert.True(await SendAsync(subscriber, 4, 1));
        Assert.Equal(new[] { 2, 1, 1 }, services.GetRequiredService<Probe>().Sizes);
        var fresh = await CurrentAsync(services, _first, "a");
        Assert.Equal(1L, fresh.Value_Long);
        Assert.Equal(Epoch.AddMinutes(4), fresh.DateTime);
    }

    /// <summary>实际落库前失败时不能发布候选，提交后失去响应时不能继续信任旧基线。</summary>
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task UnknownWrite_DropsCachedValuesAndNeverRetriesInsideTheBatch(string mode)
    {
        using var ordered = SonnetDbWriteRecovery.Enable(Stop);
        await using var services = Open();
        await SeedAsync(services);
        var subscriber = Subscriber(services);
        var probe = services.GetRequiredService<Probe>();
        Assert.True(await SendAsync(subscriber, 0, 1));
        probe.Fault = mode;
        await Assert.ThrowsAsync<IOException>(() => SendAsync(subscriber, 1, 7));
        Assert.Equal(new[] { 2, 1 }, probe.Sizes);
        Assert.Equal(mode == "before" ? 1L : 7L, (await CurrentAsync(services, _first, "a")).Value_Long);
        int replacement = mode == "before" ? 7 : 1;
        Assert.True(await SendAsync(subscriber, 2, replacement));
        Assert.Equal(new[] { 2, 1, 1 }, probe.Sizes);
        Assert.Equal((long)replacement, (await CurrentAsync(services, _first, "a")).Value_Long);
    }

    /// <summary>启用规则后即便全量缓存命中也须逐条触发。撤销绑定后可再次合批。保留键始终拒绝。</summary>
    [Fact]
    public async Task BoundRules_StillRunAndProtectedKeysRemainForbidden()
    {
        using var ordered = SonnetDbWriteRecovery.Enable(Stop);
        await using var services = Open();
        await SeedAsync(services);
        var subscriber = Subscriber(services);
        Assert.True(await SendAsync(subscriber, 0, 1));
        _hasRules = true;
        Assert.False(await SendAsync(subscriber, 1, 1));
        await subscriber.StoreAttributeData(Message(_first, 1, ("a", 1))).WaitAsync(Stop);
        await subscriber.StoreAttributeData(Message(_first, -1, ("a", 8))).WaitAsync(Stop);
        Assert.Equal(2, _callbacks);
        _hasRules = false;
        Assert.True(await SendAsync(subscriber, 2, 1));
        var reserved = Message(_first, 3, ("a", 55), (Constants._EdgeCollectionConfig.ToLowerInvariant(), "bad"));
        Assert.False(await subscriber.TryStoreAttributesAsync([reserved, Message(_second, 3, ("a", 9))]));
        await Assert.ThrowsAsync<AggregateException>(() => subscriber.StoreAttributeData(reserved).WaitAsync(Stop));
        Assert.Equal(new[] { 2 }, services.GetRequiredService<Probe>().Sizes);
        Assert.Equal(1L, (await CurrentAsync(services, _first, "a")).Value_Long);
        Assert.Equal(2, _callbacks);
    }

    /// <summary>只清理本例创建的专属目录，所有服务及数据库在退出各测试时先关闭。</summary>
    public void Dispose()
    {
        _deadline.Dispose();
        _root.Refresh();
        if (_root.Exists && _root.LinkTarget == null && _root.Name.StartsWith("iotsharp-delta-cache-", StringComparison.Ordinal)
            && _root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            _root.Delete(recursive: true);
    }
}
