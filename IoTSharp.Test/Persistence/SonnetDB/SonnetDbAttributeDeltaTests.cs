#nullable enable
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>独立嵌入库同时验证差量 EF 和显式多值条件写入，复核实际行、数据来源、时间及回滚。</summary>
public sealed class SonnetDbAttributeDeltaTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("iotsharp-delta-");
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();
    private static readonly DateTime Stamp = DateTime.UnixEpoch.AddDays(12000).AddTicks(27);

    private ServiceProvider Services(bool native, IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContextPool<ApplicationDbContext>(options =>
        {
            options.UseSonnetDB($"Data Source={Path.Combine(_root.FullName, "data")}");
            if (interceptor != null)
                options.AddInterceptors(interceptor);
        });
        services.AddSonnetDbAttributeBatchContext(128, false);
        services.AddSonnetDbAttributeDeltaWriter(native);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static AttributeLatest Value(Guid device, string key, object value, int seconds = 0,
        DataSide side = DataSide.ClientSide)
    {
        var row = new AttributeLatest
        {
            Catalog = DataCatalog.AttributeLatest, DeviceId = device, KeyName = key,
            DateTime = Stamp.AddSeconds(seconds), DataSide = side
        };
        row.FillKVToMe(new KeyValuePair<string, object>(key, value));
        return row;
    }

    /// <summary>两设备同名键不串行，同值不刷新时间，旧值不覆盖，等时间戳按消息顺序接收类型变化。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upsert_MixedInsertUpdateUnchangedAndOlder(bool native)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var services = Services(native);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredKeyedService<ApplicationDbContext>(typeof(AttributeLatest));
        var writer = services.GetRequiredService<IQueuedAttributeDeltaWriter>();
        await db.Database.EnsureCreatedAsync(token);
        Assert.Equal(0, await writer.UpsertAsync(db, [], token));
        var initial = new[] { _first, _second }.SelectMany(device => Enumerable.Range(0, 43)
            .Select(i => new QueuedAttributeDelta(Value(device, $"key{i}", (long)i), null))).ToArray();
        Assert.Equal(86, await writer.UpsertAsync(db, initial, token));
        var before = (await db.AttributeLatest.AsNoTracking().ToListAsync(token))
            .ToDictionary(row => (row.DeviceId, row.KeyName));
        const string special = "Key':{0}";
        QueuedAttributeDelta[] deltas =
        [
            new(Value(_first, "key0", "online", side: DataSide.ServerSide), before[(_first, "key0")]),
            new(Value(_first, "key1", 1L, 5), before[(_first, "key1")]),
            new(Value(_first, "key2", 8L, -2), before[(_first, "key2")]),
            new(Value(_second, "key1", 1d, 2), before[(_second, "key1")]),
            new(Value(_second, "key2", false, 3), before[(_second, "key2")]),
            new(Value(_second, special, "from'raw", 4), null),
            new(Value(_first, "stamp", Stamp, 8), null),
            new(Value(_first, "bytes", new byte[] { 0, 1, 2 }), null)
        ];
        Assert.Equal(6, await writer.UpsertAsync(db, deltas, token));
        var rows = (await db.AttributeLatest.AsNoTracking().ToListAsync(token))
            .ToDictionary(row => (row.DeviceId, row.KeyName));
        Assert.Equal(89, rows.Count);
        Assert.Equal(DataSide.ClientSide, rows[(_first, "key0")].DataSide);
        Assert.Equal("online", rows[(_first, "key0")].Value_String);
        Assert.Equal(Stamp, rows[(_first, "key1")].DateTime);
        Assert.Equal(2L, rows[(_first, "key2")].Value_Long);
        Assert.Equal(0L, rows[(_second, "key0")].Value_Long);
        Assert.Equal(DataType.Double, rows[(_second, "key1")].Type);
        Assert.Equal(1d, rows[(_second, "key1")].Value_Double);
        Assert.Equal(Stamp.AddSeconds(2), rows[(_second, "key1")].DateTime);
        Assert.Equal(false, rows[(_second, "key2")].Value_Boolean);
        Assert.Equal("from'raw", rows[(_second, special)].Value_String);
        Assert.Equal(Stamp, rows[(_first, "stamp")].Value_DateTime);
        Assert.Equal(new byte[] { 0, 1, 2 }, rows[(_first, "bytes")].Value_Binary);
        Assert.Equal(DataType.Long, before[(_first, "key0")].Type);
        Assert.Equal(0, await writer.UpsertAsync(db, [
            new(Value(_first, "bytes", new byte[] { 0, 1, 2 }, 9), rows[(_first, "bytes")]),
            new(Value(_first, "stamp", Stamp, 9), rows[(_first, "stamp")])
        ], token));
        if (native)
        {
            // 服务器已存在同值或较新值，SQL 必须自行判断，出现行数差异时回滚已发送的其他类型分块。
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => writer.UpsertAsync(db, [
                new(Value(_first, "not-committed", false, 1), null),
                new(Value(_first, "key0", "online", 2), null),
                new(Value(_second, "key1", "late", 1), null)
            ], token));
            Assert.False(await db.AttributeLatest.AsNoTracking().AnyAsync(x => x.KeyName == "not-committed", token));
            var current = await db.AttributeLatest.AsNoTracking()
                .SingleAsync(x => x.DeviceId == _first && x.KeyName == "key0", token);
            Assert.Equal(Stamp, current.DateTime);
        }
    }

    private sealed class Starts : DbTransactionInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return new(result);
        }
    }

    /// <summary>专用 EF 上下文和普通原生事务都沿用配置。纯同值及旧值批次不应创建任何事务。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoChange_SkipsTransactionAndComparesDateTimeValue(bool native)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var starts = new Starts();
        await using var services = Services(native, starts);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredKeyedService<ApplicationDbContext>(typeof(AttributeLatest));
        await db.Database.EnsureCreatedAsync(token);
        var writer = services.GetRequiredService<IQueuedAttributeDeltaWriter>();
        var first = Value(_first, "record", Stamp.AddMinutes(1), 3);
        var other = Value(_second, "value", 20L, 4);
        var baseline = starts.Count;
        Assert.Equal(2, await writer.UpsertAsync(db, [new(first, null), new(other, null)], token));
        Assert.Equal(baseline + 1, starts.Count);
        Assert.Equal(0, await writer.UpsertAsync(db, [
            new(Value(_first, "record", Stamp.AddMinutes(1), 5), first),
            new(Value(_second, "value", 19L, 2), other)
        ], token));
        Assert.Equal(baseline + 1, starts.Count);
        Assert.Equal(1, await writer.UpsertAsync(db, [new(Value(_first, "record", Stamp, 3), first)], token));
        Assert.Equal(baseline + 2, starts.Count);
        var saved = await db.AttributeLatest.AsNoTracking().SingleAsync(x => x.DeviceId == _first, token);
        Assert.Equal(Stamp, saved.Value_DateTime);
        Assert.Equal(Stamp.AddSeconds(3), saved.DateTime);
    }

    /// <summary>预读后同键在外部被更新，EF 带原时间条件的更新失败时不提交同批新增。</summary>
    [Fact]
    public async Task TrackedUpdate_ConcurrentChangeRollsBackInsert()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var services = Services(false);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var writer = services.GetRequiredService<IQueuedAttributeDeltaWriter>();
        var original = Value(_first, "temperature", 10L);
        Assert.Equal(1, await writer.UpsertAsync(db, [new(original, null)], token));
        var newer = Value(_first, "temperature", 30L, 3);
        Assert.Equal(1, await writer.UpsertAsync(db, [new(newer, original)], token));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => writer.UpsertAsync(db, [
            new(Value(_second, "new", 1L), null), new(Value(_first, "temperature", 20L, 2), original)
        ], token));
        var saved = Assert.Single(await db.AttributeLatest.AsNoTracking().ToListAsync(token));
        Assert.Equal(30L, saved.Value_Long);
        Assert.Equal(Stamp.AddSeconds(3), saved.DateTime);
    }

    /// <summary>含保留键、重复键、跨设备快照或非法浮点时整批拒绝，之前的候选不会提前写出。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidInput_IsRejectedBeforeAnyWrites(bool native)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var services = Services(native);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var writer = services.GetRequiredService<IQueuedAttributeDeltaWriter>();
        var first = new QueuedAttributeDelta(Value(_first, "first", 5L), null);
        Task Reject(QueuedAttributeDelta invalid) => Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.UpsertAsync(db, [first, invalid], token));
        await Reject(first);
        await Reject(new(Value(_second, "other", 1), Value(_first, "other", 2)));
        await Reject(new(Value(_first, Constants._EdgeCollectionConfig.ToUpperInvariant(), "bad"), null));
        await Reject(new(Value(_first, Constants._EdgeCollectionConfigUpdatedAt, 2), null));
        await Reject(new(Value(_first, Constants._EdgeCollectionConfigVersion, 1), null));
        await Reject(new(Value(_first, "bad", double.NaN), null));
        Assert.Empty(await db.AttributeLatest.AsNoTracking().ToListAsync(token));
    }

    private sealed class AbortSecondCommand : DbCommandInterceptor
    {
        public int Writes;
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ON CONFLICT", StringComparison.Ordinal) && ++Writes == 2)
                throw new InvalidOperationException("synthetic second statement failure");
            return new(result);
        }
    }

    /// <summary>原生多值语句拆块后发生异常，先前已送达的块也必须随整个事务回滚。</summary>
    [Fact]
    public async Task Native_SecondStatementFailureRollsBackFirstChunk()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var interceptor = new AbortSecondCommand();
        await using var services = Services(true, interceptor);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var writer = services.GetRequiredService<IQueuedAttributeDeltaWriter>();
        var rows = Enumerable.Range(0, 49).Select(i => new QueuedAttributeDelta(Value(_first, $"attr{i}", i), null)).ToArray();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.UpsertAsync(db, rows, token));
        Assert.Equal("synthetic second statement failure", error.Message);
        Assert.Equal(2, interceptor.Writes);
        Assert.Empty(await db.AttributeLatest.AsNoTracking().ToListAsync(token));
    }

    public void Dispose()
    {
        _root.Refresh();
        if (_root.Exists && _root.LinkTarget == null && _root.Name.StartsWith("iotsharp-delta-", StringComparison.Ordinal)
            && _root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            _root.Delete(recursive: true);
    }
}
