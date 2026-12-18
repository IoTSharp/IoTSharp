#nullable enable
using System;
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
