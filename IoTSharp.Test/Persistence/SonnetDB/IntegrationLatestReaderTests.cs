#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Services.Integrations;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class IntegrationLatestReaderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("iotsharp-integration-page-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    [Fact]
    public async Task RelationalPage_RestrictsKeysAndDevicesAndRetainsMissingDevices()
    {
        await using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(_timeout.Token);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var outside = Guid.NewGuid();
        var now = DateTime.UtcNow.Date;
        db.AttributeLatest.AddRange(
            Attribute(a, "Id", "A"), Attribute(a, "stationId", "station-1"),
            Attribute(b, "plazaId", "plaza-2"), Attribute(outside, "Id", "outside"));
        db.TelemetryLatest.AddRange(
            Point(a, "version", "V5", now), Point(a, "Id", "A-1", now.AddMinutes(-8)),
            Point(a, "other", "ignored", now), Point(outside, "version", "outside", now));
        await db.SaveChangesAsync(_timeout.Token);
        db.ChangeTracker.Clear();
        var storage = new EFStorage(NullLogger<EFStorage>.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AppSettings()));
        var subject = new IntegrationLatestReader(db, storage);
        var result = await subject.ReadAsync([b, a, empty], ["plazaId", "Id"], ["version", "Id"], _timeout.Token);

        Assert.Equal(new[] { b, a, empty }, result.Select(row => row.DeviceId));
        Assert.Equal("plaza-2", Assert.Single(result[0].Attributes).Value);
        Assert.Empty(result[0].Telemetry);
        Assert.Equal("Id", Assert.Single(result[1].Attributes).Key);
        Assert.Equal("A", result[1].Attributes["Id"]);
        Assert.Equal(2, result[1].Telemetry.Count);
        Assert.Equal("V5", result[1].Telemetry["version"].Value);
        Assert.Equal(DateTimeKind.Utc, result[1].Telemetry["version"].Timestamp.Kind);
        Assert.Equal(now.AddMinutes(-8), result[1].Telemetry["Id"].Timestamp);
        Assert.Empty(result[2].Telemetry);
        Assert.Empty(result[2].Attributes);
        Assert.Empty(db.ChangeTracker.Entries());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            subject.ReadAsync([a], ["clientSecret"], ["version"], _timeout.Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            subject.ReadAsync([a], [], ["Version"], _timeout.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            subject.ReadAsync([a], [], ["version"], new CancellationToken(true)));
    }

    [Fact]
    public async Task EmbeddedPage_UsesSeparateTimestampsForSparseFieldsAndOmitsMissingMeasurements()
    {
        var storage = Storage($"Data Source={Path.Combine(_root.FullName, "telemetry")}");
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var missing = Guid.NewGuid();
        var now = DateTime.UtcNow.Date;
        await storage.StoreTelemetryBatchAsync([
            new() { DeviceId = a, ts = now, MsgBody = new() { ["version"] = "V1" } },
            new() { DeviceId = b, ts = now, MsgBody = new() { ["Id"] = "B" } },
            new() { DeviceId = a, ts = now.AddMinutes(1), MsgBody = new() { ["Id"] = "A" } },
            new() { DeviceId = a, ts = now.AddMinutes(2), MsgBody = new() { ["version"] = "V2" } }
        ]).WaitAsync(_timeout.Token);
        var subject = new IntegrationLatestReader(null!, storage);
        var result = await subject.ReadAsync([b, missing, a], [], ["version", "Id"], _timeout.Token);
        Assert.Equal("B", Assert.Single(result[0].Telemetry).Value.Value);
        Assert.Empty(result[1].Telemetry);
        Assert.Equal("V2", result[2].Telemetry["version"].Value);
        Assert.Equal(now.AddMinutes(2), result[2].Telemetry["version"].Timestamp);
        Assert.Equal("A", result[2].Telemetry["Id"].Value);
        Assert.Equal(now.AddMinutes(1), result[2].Telemetry["Id"].Timestamp);
    }

    /// <summary>真实 5.2 驱动经过回环 HTTP。验证请求按页发送，401/503 等故障不能当作空字段。</summary>
    [Theory]
    [InlineData(2, false, false)]
    [InlineData(200, false, false)]
    [InlineData(3, true, false)]
    [InlineData(3, true, true)]
    public async Task RemotePage_UsesBoundedBatchRequestsAndSkipsAbsentTables(int count, bool missing, bool afterFirst)
    {
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        var names = ids.Select(id => $"TelemetryData_{id:N}").ToArray();
        var absent = missing ? names[1] : null;
        var batches = new ConcurrentQueue<string[]>();
        var catalogReads = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            if (body.GetProperty("sql").GetString() != "SHOW MEASUREMENTS")
                return Results.BadRequest();
            Interlocked.Increment(ref catalogReads);
            var rows = names.Where(name => name != absent).Append("TelemetryData_unrelated")
                .Select(name => JsonSerializer.Serialize(new[] { name }));
            return Results.Text(SelectResult(["name"], rows.ToArray()), "application/x-ndjson");
        });
        server.MapPost("/v1/db/telemetry/sql/batch", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            var statements = body.GetProperty("statements").EnumerateArray()
                .Select(item => item.GetProperty("sql").GetString()!).ToArray();
            batches.Enqueue(statements);
            context.Response.Headers["X-SonnetDB-Sql-Result-Count"] = statements.Length.ToString();
            if (absent != null && statements.Any(sql => sql.Contains(absent, StringComparison.Ordinal)))
            {
                var error = new { error = "sql_error", message = $"measurement '{absent}' 不存在。" };
                if (!afterFirst)
                    return Results.Json(error, statusCode: 400);
                // 服务端已经产生上个结果，此时只能在 HTTP 200 流内写入错误。
                var prior = SelectResult(["column_name", "column_type", "data_type"], ["""["Id","field","STRING"]"""]);
                return Results.Text(prior + "\n" + JsonSerializer.Serialize(error), "application/x-ndjson");
            }
            var results = statements.Select(sql =>
            {
                if (sql.StartsWith("DESCRIBE MEASUREMENT", StringComparison.Ordinal))
                    return SelectResult(["column_name", "column_type", "data_type"],
                        ["""["version","field","STRING"]""", """["Id","field","STRING"]"""]);
                var key = sql.StartsWith("SELECT time, \"version\"", StringComparison.Ordinal) ? "version" : "Id";
                var table = sql.Split('"')[3];
                var index = Array.IndexOf(names, table);
                if (index < 0 || !sql.EndsWith("ORDER BY time DESC LIMIT 1", StringComparison.Ordinal))
                    throw new InvalidOperationException("unexpected SQL");
                if (count == 200 && index == 0)
                    return SelectResult(["time", key], key == "version" ? [] : ["[1796817587814,null]"]);
                return SelectResult(["time", key], [JsonSerializer.Serialize(new object[] { 1796817587814L, key + index })]);
            });
            return Results.Text(string.Join("\n", results), "application/x-ndjson");
        });

        await server.StartAsync(_timeout.Token);
        try
        {
            var protocol = count == 200 ? "" : "Protocol=Rest;";
            var storage = Storage($"Data Source=sonnetdb+{server.Urls.Single()}/telemetry;{protocol}Timeout=5");
            var subject = new IntegrationLatestReader(null!, storage);
            var result = await subject.ReadAsync(ids, [], ["version", "Id"], _timeout.Token);
            Assert.Equal(ids, result.Select(row => row.DeviceId));
            Assert.Equal(missing ? 1 : 0, catalogReads);
            Assert.Equal((missing ? 1 : 0) + (count + 127) / 128 + (2 * count + 126) / 127, batches.Count);
            Assert.All(batches, statements => Assert.InRange(statements.Length, 2, 128));
            for (var i = 0; i < count; i++)
            {
                _timeout.Token.ThrowIfCancellationRequested();
                if ((missing && i == 1) || (count == 200 && i == 0))
                {
                    Assert.Empty(result[i].Telemetry);
                    continue;
                }
                Assert.Equal("version" + i, result[i].Telemetry["version"].Value);
                Assert.Equal("Id" + i, result[i].Telemetry["Id"].Value);
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(shutdown.Token);
        }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(503)]
    public async Task RemotePage_RejectsFailuresWithoutPerDeviceRetry(int status)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        var requests = 0;
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql/batch", () =>
        {
            Interlocked.Increment(ref requests);
            return Results.Json(new { error = "sql_overloaded", message = "unavailable" }, statusCode: status);
        });
        await server.StartAsync(_timeout.Token);
        try
        {
            var storage = Storage($"Data Source=sonnetdb+{server.Urls.Single()}/telemetry;Protocol=Rest;Timeout=5");
            var subject = new IntegrationLatestReader(null!, storage);
            await Assert.ThrowsAsync<global::SonnetDB.Data.SndbServerException>(() =>
                subject.ReadAsync([Guid.NewGuid(), Guid.NewGuid()], [], ["version"], _timeout.Token));
            Assert.Equal(1, requests);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(shutdown.Token);
        }
    }

    private static string SelectResult(string[] columns, string[] rows)
        => string.Join("\n", new[] { JsonSerializer.Serialize(new { type = "meta", columns }) }.Concat(rows)
            .Append(JsonSerializer.Serialize(new { type = "end", rowCount = rows.Length, recordsAffected = -1 })));

    private static SonnetDBStorage Storage(string connection)
        => new(NullLogger<SonnetDBStorage>.Instance, Options.Create(new AppSettings
        {
            ConnectionStrings = new Dictionary<string, string> { ["TelemetryStorage"] = connection }
        }));

    private ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB($"Data Source={Path.Combine(_root.FullName, "db")}"));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static AttributeLatest Attribute(Guid id, string key, string value)
        => new() { DeviceId = id, KeyName = key, Type = DataType.String, Value_String = value, DateTime = DateTime.UtcNow };

    private static TelemetryLatest Point(Guid id, string key, string value, DateTime time)
        => new() { DeviceId = id, KeyName = key, Type = DataType.String, Value_String = value, DateTime = time };

    public void Dispose()
    {
        _timeout.Dispose();
        _root.Refresh();
        if (_root.Exists && _root.LinkTarget == null && _root.Name.StartsWith("iotsharp-integration-page-", StringComparison.Ordinal)
            && _root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            _root.Delete(recursive: true);
    }
}
