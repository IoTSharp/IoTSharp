#nullable enable
using System;
using System.IO;
using EasyCaching.Core;
using IoTSharp.EventBus;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SonnetDB.Data;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证属性事务只重试明确未获准创建的会话。</summary>
public sealed class SonnetDbAttributeTransactionTests
{
    private static SndbServerException Denied() => new("transaction_limit", "busy", HttpStatusCode.ServiceUnavailable);

    /// <summary>生命周期事件和属性队列共用事务额度。只重试明确拒绝，已受理但结果未知时不推进。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task LifecycleWrites_ProtectAdmissionAndUnknownResult(bool connect, bool unknown)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var root = Directory.CreateTempSubdirectory("iotsharp-lifecycle-");
        try
        {
            var guard = new AdmissionProbe(unknown);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
            services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
            services.AddDbContext<ApplicationDbContext>(options => options
                .UseSonnetDB($"Data Source={Path.Combine(root.FullName, "db")}").AddInterceptors(guard));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync(deadline.Token);
            var device = new Device { Name = "lifecycle-limits" };
            db.Device.Add(device);
            await db.SaveChangesAsync(deadline.Token);
            int rules = 0;
            var subscriber = new EventBusSubscriber(NullLogger.Instance,
                provider.GetRequiredService<IServiceScopeFactory>(), null!, provider.GetRequiredService<IEasyCachingProviderFactory>(),
                new EventBusOption
                {
                    AppSettings = new AppSettings { CachingUseIn = CachingUseIn.InMemory },
                    RunRules = (_, _, _) => { rules++; return Task.CompletedTask; }
                });
            using var ordered = SonnetDbWriteRecovery.Enable(deadline.Token);
            Task WriteAsync() => connect
                ? subscriber.Connect(device.Id, ConnectStatus.Connected)
                : subscriber.Active(device.Id, ActivityStatus.Activity, DateTime.UtcNow);
            if (unknown)
            {
                var error = await Assert.ThrowsAsync<SndbServerException>(WriteAsync);
                Assert.Equal(SonnetDbWriteRecovery.Outcome.Partial, SonnetDbWriteRecovery.Classify(error));
            }
            else
                await WriteAsync();
            Assert.Equal(unknown ? 1 : 2, guard.Count);
            Assert.Equal(unknown ? 0 : 1, rules);
            Assert.Equal(unknown ? 0 : 2, await db.AttributeLatest.CountAsync(x => x.DeviceId == device.Id, deadline.Token));
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget == null
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && root.Name.StartsWith("iotsharp-lifecycle-", StringComparison.Ordinal))
                root.Delete(true);
        }
    }

    private sealed class AdmissionProbe(bool unknown) : SaveChangesInterceptor
    {
        internal int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AttributeLatest>().Any() && ++Count == 1)
            {
                if (unknown)
                    throw new IOException("Unknown outcome");
                throw Denied();
            }
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>可串行化提交仅接受直接的 HTTP 400 确定性错误。其他事务、包装错误和未知结果不能重新写入。</summary>
    [Fact]
    public void WatermarkCommit_RejectsUnknownOrWrappedErrors()
    {
        const string conflict = "table_serialization_conflict";
        var exact = new SndbServerException(conflict, "rollback", HttpStatusCode.BadRequest);
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(exact));
        using var ordered = SonnetDbWriteRecovery.Enable();
        Assert.True(SonnetDbWriteRecovery.IsRejectedAttributeCommit(exact));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new SndbServerException(conflict, "wrong", HttpStatusCode.OK)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new SndbServerException("table_concurrency_conflict", conflict, HttpStatusCode.BadRequest)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new SndbServerException("sql_outcome_unknown", conflict, HttpStatusCode.OK, exact)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(SonnetDbWriteRecovery.AfterEarlierWrites(exact)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new DbUpdateException("save", exact)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new InvalidOperationException(conflict)));
        Assert.False(SonnetDbWriteRecovery.IsRejectedAttributeCommit(new AggregateException(exact, new TimeoutException())));
    }

    /// <summary>核对现用远程客户端对明确 HTTP 400 的映射，不用异常文字模拟状态。</summary>
    [Fact]
    public async Task WatermarkCommit_RemoteSerializationConflictRemainsTyped()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        const string path = "/v1/db/attributes/sql/transactions";
        var id = Guid.NewGuid().ToString("N");
        int commits = 0;
        server.MapPost(path, () => Results.Json(new { id, isolationLevel = "serializable" }));
        server.MapPost(path + "/" + id + "/commit", () =>
        {
            Interlocked.Increment(ref commits);
            return Results.Json(new { error = "table_serialization_conflict", message = "rollback" }, statusCode: 400);
        });
        await server.StartAsync(token);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
            services.AddDbContext<ApplicationDbContext>(o =>
                o.UseSonnetDB($"Data Source=sonnetdb+{server.Urls.Single()}/attributes;Protocol=Rest;Timeout=3"));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            using var ordered = SonnetDbWriteRecovery.Enable(token);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
            var error = await Assert.ThrowsAsync<SndbServerException>(() => tx.CommitAsync(token));
            Assert.True(SonnetDbWriteRecovery.IsRejectedAttributeCommit(error));
            Assert.Equal(1, commits);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(stop.Token);
        }
    }

    /// <summary>真实 EF 自动事务收到 503 后允许再建会话。后续 400 立即结束，期间未发送任何 DML。</summary>
    [Fact]
    public async Task SaveQueuedAttributes_RetriesRejectedSessionOnly()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        int starts = 0, writes = 0;
        server.MapPost("/v1/db/attributes/sql/transactions", () =>
            Interlocked.Increment(ref starts) == 1
                ? Results.Json(new { error = "transaction_limit", message = "busy" }, statusCode: 503)
                : Results.Json(new { error = "other", message = "stop" }, statusCode: 400));
        server.MapPost("/v1/db/attributes/sql", () => { Interlocked.Increment(ref writes); return Results.BadRequest(); });
        await server.StartAsync(stop.Token);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
            services.AddDbContext<ApplicationDbContext>(o =>
                o.UseSonnetDB($"Data Source=sonnetdb+{server.Urls.Single()}/attributes;Protocol=Rest;Timeout=3"));
            await using var provider = services.BuildServiceProvider();
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var id = Guid.NewGuid();
            AttributeLatest Row(string key) => new()
            {
                DeviceId = id, KeyName = key, Catalog = DataCatalog.AttributeData, DateTime = DateTime.UtcNow,
                DataSide = DataSide.ClientSide, Value_Long = 1, Type = DataType.Long
            };
            db.AttributeLatest.AddRange(Row("a"), Row("b"));
            using var ordered = SonnetDbWriteRecovery.Enable(stop.Token);
            var error = await Assert.ThrowsAnyAsync<Exception>(() =>
                SonnetDbWriteRecovery.SaveQueuedAttributesAsync(db.SaveChangesAsync, NullLogger.Instance, stop.Token));
            Assert.Equal("other", Assert.IsType<SndbServerException>(error.GetBaseException()).Error);
            Assert.Equal(2, starts);
            Assert.Equal(0, writes);
            Assert.All(db.ChangeTracker.Entries<AttributeLatest>(), entry => Assert.Equal(EntityState.Added, entry.State));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(shutdown.Token);
        }
    }

    /// <summary>只穿透单一 EF 错误，未知提交、部分写入和多因异常均保持原异常。</summary>
    [Theory]
    [InlineData("wrapped", 2)]
    [InlineData("unknown", 1)]
    [InlineData("partial", 1)]
    [InlineData("multiple", 1)]
    [InlineData("wrongStatus", 1)]
    [InlineData("notQueued", 1)]
    public async Task SaveQueuedAttributes_PreservesUnknownOutcomes(string mode, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var scope = mode == "notQueued" ? default : SonnetDbWriteRecovery.Enable(timeout.Token);
        Exception failure = mode switch
        {
            "wrapped" => new DbUpdateException("wrapped", Denied()),
            "unknown" => new SndbServerException("sql_outcome_unknown", "commit", HttpStatusCode.OK, Denied()),
            "partial" => SonnetDbWriteRecovery.AfterEarlierWrites(Denied()),
            "multiple" => new AggregateException(Denied(), new TimeoutException()),
            "wrongStatus" => new SndbServerException("transaction_limit", "other", HttpStatusCode.BadRequest),
            _ => Denied()
        };
        int attempts = 0;
        Task<int> Save(CancellationToken _) => ++attempts == 1 ? Task.FromException<int>(failure) : Task.FromResult(43);
        Task<int> Run() => SonnetDbWriteRecovery.SaveQueuedAttributesAsync(Save, NullLogger.Instance, timeout.Token);
        if (expected == 2)
            Assert.Equal(43, await Run());
        else
            Assert.Same(failure, await Assert.ThrowsAnyAsync<Exception>(Run));
        Assert.Equal(expected, attempts);
    }

    /// <summary>服务停止时可取消等待，不发起新请求。</summary>
    [Fact]
    public async Task SaveQueuedAttributes_CancellationStopsBackoff()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ordered = SonnetDbWriteRecovery.Enable(stop.Token);
        int attempts = 0;
        Task<int> Save(CancellationToken _)
        {
            attempts++;
            stop.Cancel();
            return Task.FromException<int>(Denied());
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SonnetDbWriteRecovery.SaveQueuedAttributesAsync(Save, NullLogger.Instance, stop.Token));
        Assert.Equal(1, attempts);
    }
}
