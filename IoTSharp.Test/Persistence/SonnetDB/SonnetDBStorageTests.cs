using IoTSharp.Test;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Backup;
using SonnetDB.Data;
using Xunit;
using Xunit.Abstractions;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>集中验证 SonnetDBStorageTests 相关的测试行为。</summary>
public sealed class SonnetDBStorageTests : IDisposable
{
    private readonly string _root;
    private readonly ITestOutputHelper _output;

    /// <summary>验证 SonnetDBStorageTests 对应的测试场景。</summary>
    public SonnetDBStorageTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "iotsharp-sonnetdb-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    public void Dispose()
    {
        TryDeleteDirectory(_root);
    }

    /// <summary>验证 IsMissingMeasurement_WhenTransportReportsMissingMeasurement_ReturnsTrue 对应的测试场景。</summary>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK)]
    public void IsMissingMeasurement_WhenTransportReportsMissingMeasurement_ReturnsTrue(HttpStatusCode statusCode)
    {
        var exception = new SndbServerException(
            "sql_error",
            "measurement 'TelemetryData_device' does not exist",
            statusCode);

        Assert.True(SonnetDBStorage.IsMissingMeasurement(exception));
    }

    /// <summary>验证 IsMissingMeasurement_WhenErrorIsUnrelated_ReturnsFalse 对应的测试场景。</summary>
    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "sql_error", "measurement 'TelemetryData_device' does not exist")]
    [InlineData(HttpStatusCode.OK, "frame_transport_error", "measurement 'TelemetryData_device' does not exist")]
    [InlineData(HttpStatusCode.OK, "sql_error", "column 'temperature' does not exist")]
    public void IsMissingMeasurement_WhenErrorIsUnrelated_ReturnsFalse(
        HttpStatusCode statusCode,
        string error,
        string message)
    {
        var exception = new SndbServerException(error, message, statusCode);

        Assert.False(SonnetDBStorage.IsMissingMeasurement(exception));
    }

    /// <summary>验证 StoreTelemetryBatch_WriteFailure_StopsAndPreservesPriorRequestOutcome 对应的测试场景。</summary>
    [Theory]
    [InlineData(false, SonnetDbWriteRecovery.Required, true)]
    [InlineData(true, SonnetDbWriteRecovery.Required, true)]
    [InlineData(false, "sql_error", true)]
    [InlineData(true, "sql_error", true)]
    [InlineData(false, "unexpected_count", true)]
    [InlineData(true, "unexpected_count", false)]
    [InlineData(true, "all_written", true)]
    [InlineData(false, SonnetDbWriteRecovery.Required, true, true)]
    [InlineData(true, SonnetDbWriteRecovery.Required, true, true)]
    [InlineData(false, "unexpected_count", true, true)]
    public async Task StoreTelemetryBatch_WriteFailure_StopsAndPreservesPriorRequestOutcome(
        bool firstWriteSucceeded, string errorCode, bool fromQueue, bool conflictAfterPendingRow = false)
    {
        const string describe = """
            {"type":"meta","columns":["column_name","column_type","data_type"]}
            ["temperature","field","FLOAT"]
            ["temperature_string","field","FLOAT"]
            ["humidity","field","INT"]
            {"type":"end","rowCount":3,"recordsAffected":-1}
            """;
        const string written = """
            {"type":"end","rowCount":0,"recordsAffected":1}
            """;
        const string unexpectedCount = """
            {"type":"end","rowCount":0,"recordsAffected":0}
            """;
        var insertRequests = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql", async (HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync<System.Text.Json.JsonElement>(context.RequestAborted);
            string? sql = request.GetProperty("sql").GetString();
            // 根据当前测试条件选择对应的验证路径。
            if (sql?.StartsWith("DESCRIBE MEASUREMENT", StringComparison.Ordinal) == true)
                return Results.Text(describe, "application/x-ndjson");

            // 根据当前测试条件选择对应的验证路径。
            if (sql?.StartsWith("INSERT INTO", StringComparison.Ordinal) != true)
                return Results.BadRequest();

            insertRequests.Enqueue(sql);
            // 根据当前测试条件选择对应的验证路径。
            if (errorCode == "all_written" || (firstWriteSucceeded && insertRequests.Count == 1))
                return Results.Text(written, "application/x-ndjson");
            // 根据当前测试条件选择对应的验证路径。
            if (errorCode == "unexpected_count")
                return Results.Text(unexpectedCount, "application/x-ndjson");

            return Results.Json(new { error = errorCode, message = "Synthetic write failure." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await server.StartAsync(timeout.Token);
        try
        {
            var settings = new AppSettings
            {
                ConnectionStrings = new Dictionary<string, string>
                {
                    ["TelemetryStorage"] = $"Data Source=sonnetdb+{server.Urls.Single()}/telemetry;Protocol=Rest;Timeout=2;RemoteWriteBatchSize=1"
                }
            };
            var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
            var device = Guid.NewGuid();
            var timestamp = new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);
            PlayloadData[] messages =
            [
                CreatePayload(device, timestamp, new() { ["temperature"] = 100.0 }),
                CreatePayload(device, timestamp.AddSeconds(-1), new() { ["temperature"] = 101.0, ["humidity"] = 60L }),
                CreatePayload(device, timestamp, new() { ["temperature"] = 102.0 }),
            ];
            if (conflictAfterPendingRow)
            {
                // 校验冲突之前的待写行若遭拒绝或结果未知，不能越过它报告后面的坏消息。
                messages[firstWriteSucceeded ? 2 : 1].MsgBody["temperature"] = "not-a-number";
            }
            // 根据当前测试条件选择对应的验证路径。
            if (errorCode == "all_written")
            {
                using var recovery = SonnetDbWriteRecovery.Enable();
                var report = await storage.StoreTelemetryBatchAsync(messages);
                Assert.True(report.IsComplete);
                Assert.Equal(3, report.WrittenRows);
                var time = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds();
                Assert.Collection(insertRequests,
                    sql => Assert.Contains($"VALUES ({time}, FLOAT '100')", sql),
                    sql => Assert.Contains($"VALUES ({time - 1000}, 60, FLOAT '101')", sql),
                    sql => Assert.Contains($"VALUES ({time}, FLOAT '102')", sql));
                return;
            }
            // 根据当前测试条件选择对应的验证路径。
            if (fromQueue)
            {
                using var recovery = SonnetDbWriteRecovery.Enable();
                var error = await Assert.ThrowsAsync<SndbServerException>(() => storage.StoreTelemetryBatchAsync(messages));
                var expected = !firstWriteSucceeded && errorCode == SonnetDbWriteRecovery.Required
                    ? SonnetDbWriteRecovery.Required
                    : SonnetDbWriteRecovery.Partial;
                Assert.Equal(expected, error.Error);
            }
            // 前置条件未满足时，验证兼容处理分支。
            else
            {
                var report = await storage.StoreTelemetryBatchAsync(messages);
                Assert.False(report.IsComplete);
                Assert.Equal(1, report.WrittenRows);
            }

            Assert.Equal(firstWriteSucceeded ? 2 : 1, insertRequests.Count);
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await server.StopAsync(shutdown.Token);
        }
    }

    /// <summary>交错设备只发送一次多语句写请求，异步等待每个结果，保留已经确认的写入行数。</summary>
    [Theory]
    [InlineData("ok", true)]
    [InlineData("rejected", true)]
    [InlineData("missing", true)]
    [InlineData("extra", true)]
    [InlineData("wrong_count", true)]
    [InlineData("wrong_count", false)]
    public async Task StoreTelemetryBatch_RemoteInterleavedWrites_AwaitsEveryResult(string outcome, bool queued)
    {
        const string describe = """
            {"type":"meta","columns":["column_name","column_type","data_type"]}
            ["temperature","field","FLOAT"]
            {"type":"end","rowCount":1,"recordsAffected":-1}
            """;
        const string one = """{"type":"end","rowCount":0,"recordsAffected":1}""";
        const string two = """{"type":"end","rowCount":0,"recordsAffected":2}""";
        var requests = new ConcurrentQueue<string[]>();
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            return body.GetProperty("sql").GetString()!.StartsWith("DESCRIBE MEASUREMENT", StringComparison.Ordinal)
                ? Results.Text(describe, "application/x-ndjson")
                : Results.BadRequest();
        });
        server.MapPost("/v1/db/telemetry/sql/batch", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            requests.Enqueue(body.GetProperty("statements").EnumerateArray()
                .Select(item => item.GetProperty("sql").GetString()!).ToArray());
            received.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(4), context.RequestAborted);
            if (outcome == "rejected")
                return Results.Json(new { error = SonnetDbWriteRecovery.Required, message = "Synthetic rejection." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var results = outcome switch
            {
                "missing" => new[] { one, two },
                "extra" => new[] { one, two, one, one },
                "wrong_count" => new[] { one, one, one },
                _ => new[] { one, two, one }
            };
            context.Response.Headers["X-SonnetDB-Sql-Result-Count"] =
                results.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Text(string.Join("\n", results), "application/x-ndjson");
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await server.StartAsync(timeout.Token);
        try
        {
            var settings = new AppSettings
            {
                ConnectionStrings = new Dictionary<string, string>
                {
                    ["TelemetryStorage"] = $"Data Source=sonnetdb+{server.Urls.Single()}/telemetry;Protocol=Rest;Timeout=6;RemoteWriteBatchSize=3"
                }
            };
            var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var messages = new[] { CreatePayload(a, 1.0), CreatePayload(b, 2.0), CreatePayload(b, 3.0), CreatePayload(a, 4.0) };
            using var recovery = queued ? SonnetDbWriteRecovery.Enable() : default;
            var write = storage.StoreTelemetryBatchAsync(messages);
            await received.Task.WaitAsync(timeout.Token);
            Assert.False(write.IsCompleted);
            release.TrySetResult(true);
            if (queued && outcome != "ok")
            {
                var error = await Assert.ThrowsAsync<SndbServerException>(() => write);
                Assert.Equal(outcome == "rejected" ? SonnetDbWriteRecovery.Required : SonnetDbWriteRecovery.Partial, error.Error);
            }
            else
            {
                var report = await write;
                Assert.Equal(outcome == "ok", report.IsComplete);
                Assert.Equal(outcome == "ok" ? 4 : 1, report.WrittenRows);
            }
            Assert.Collection(Assert.Single(requests),
                sql => Assert.Contains($"TelemetryData_{a:N}", sql),
                sql => Assert.Contains($"TelemetryData_{b:N}", sql),
                sql => Assert.Contains($"TelemetryData_{a:N}", sql));
        }
        finally
        {
            release.TrySetResult(true);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await server.StopAsync(shutdown.Token);
        }
    }

    /// <summary>核对交错设备的请求、每个摄取键和设备内顺序。同一批设备交替上报不同列时不可跨组重排。</summary>
    [Theory]
    [InlineData(2, 2, false)]
    [InlineData(16, 40, false)]
    [InlineData(16, 40, true)]
    [InlineData(16, 40, false, 170, 1)]
    [InlineData(16, 40, false, 400, 2)]
    [InlineData(128, 5, false)]
    [InlineData(320, 2, false)]
    [InlineData(640, 1, false)]
    [InlineData(124, 6, false, 0, 1, "same")]
    [InlineData(124, 6, false, 0, 1, "alternating")]
    [InlineData(2, 2, false, 0, 1, "unprotected")]
    [InlineData(2, 2, false, 0, 1, "replay")]
    public async Task RemoteDeviceGrouping_ValidatesReceiptAndOrder(int devices, int rounds, bool incomplete,
        int padding = 0, int windows = 1, string scenario = "same")
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        var requests = new ConcurrentQueue<string[]>();
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql", async (HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            if (request.GetProperty("sql").GetString()!.StartsWith("SELECT time", StringComparison.Ordinal))
                return Results.Text("""
                    {"type":"meta","columns":["time"]}
                    {"type":"end","rowCount":0,"recordsAffected":-1}
                    """, "application/x-ndjson");
            return Results.Text("""
                {"type":"meta","columns":["column_name","column_type","data_type"]}
                ["temperature","field","FLOAT"]
                ["humidity","field","FLOAT"]
                ["__iotsharp_ingestion_key","field","STRING"]
                {"type":"end","rowCount":3,"recordsAffected":-1}
                """, "application/x-ndjson");
        });
        server.MapPost("/v1/db/telemetry/sql/batch", async (HttpContext context) =>
        {
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            var statements = body.GetProperty("statements").EnumerateArray()
                .Select(item => item.GetProperty("sql").GetString()!).ToArray();
            requests.Enqueue(statements);
            var responses = statements.Select((sql, index) =>
            {
                var rows = sql.Split("probe_").Length - 1;
                if (incomplete && index == 1 && rows > 1)
                    rows--;
                return JsonSerializer.Serialize(new { type = "end", rowCount = 0, recordsAffected = rows });
            });
            context.Response.Headers["X-SonnetDB-Sql-Result-Count"] = statements.Length.ToString();
            return Results.Text(string.Join("\n", responses), "application/x-ndjson");
        });
        await server.StartAsync(limit.Token);
        try
        {
            var ids = Enumerable.Range(0, devices).Select(_ => Guid.NewGuid()).ToArray();
            var batch = Enumerable.Range(0, Math.Min(640, devices * rounds)).Select(index =>
            {
                var message = CreatePayload(ids[index % devices], index + 0.5);
                if (scenario == "alternating" && index / devices % 2 == 1)
                    message.MsgBody = new() { ["humidity"] = index + 0.5 };
                message.IsRecoveryReplay = scenario == "replay" && index == 1;
                message.ts = DateTime.UnixEpoch.AddSeconds(index);
                message.IngestionKey = $"probe_{index:D4}_" + new string('x', padding);
                return message;
            }).ToArray();
            using var recovery = scenario == "unprotected" ? default : SonnetDbWriteRecovery.Enable(limit.Token);
            using var diagnostics = new SonnetDbWriteWindow();
            foreach (bool grouped in new[] { false, true })
            {
                limit.Token.ThrowIfCancellationRequested();
                requests.Clear();
                var storage = CreateStorage("TelemetryData",
                    $"sonnetdb+{server.Urls.Single()}/telemetry;Protocol=Rest;Timeout=8;RemoteWriteBatchSize=128;RemoteGroupByDevice={grouped}");
                var reason = !grouped ? "disabled" : scenario is "unprotected" or "replay" ? scenario : "grouped";
                bool merged = grouped && scenario == "same";
                var expectedGroups = merged ? devices * windows : batch.Length;
                var write = storage.StoreTelemetryBatchAsync(batch);
                if (grouped && incomplete)
                {
                    var error = await Assert.ThrowsAsync<SndbServerException>(() => write);
                    Assert.Equal(SonnetDbWriteRecovery.Partial, error.Error);
                }
                else
                {
                    var report = await write.WaitAsync(limit.Token);
                    Assert.True(report.IsComplete);
                    Assert.Equal(batch.Length, report.WrittenRows);
                    Assert.Equal(expectedGroups, report.BatchCount);
                }
                Assert.Equal(merged ? windows * ((devices + 127) / 128) : (batch.Length + 127) / 128, requests.Count);
                Assert.All(requests, request => Assert.InRange(request.Length, 1, 128));
                var statements = requests.SelectMany(s => s).ToArray();
                Assert.Equal(expectedGroups, statements.Length);
                var logger = new WriteLogger();
                diagnostics.Flush(logger, 30);
                diagnostics.Flush(logger, 30);
                var summary = Assert.Single(logger.Messages);
                Assert.Contains($"over 30s. Configured={grouped} AutoCreate=True Limit=128 Reason={reason} Batches=1", summary);
                Assert.Contains($"Failed={(grouped && incomplete ? 1 : 0)} Messages={batch.Length} Devices={devices} ", summary);
                Assert.Contains($"Groups={expectedGroups} Requests={requests.Count} Appends={batch.Length - expectedGroups} ", summary);
                Assert.Contains($"ColumnChanges={(grouped && scenario == "alternating" ? batch.Length - devices : 0)} ", summary);
                Assert.Contains($"ByteSplits={(merged ? windows - 1 : 0)} ", summary);
                Assert.DoesNotContain("probe_", summary);
                Assert.DoesNotContain(ids[0].ToString("N"), summary);
                foreach (var id in ids)
                {
                    var sql = string.Join(" ", statements.Where(s => s.Contains(id.ToString("N"), StringComparison.Ordinal)));
                    var keys = System.Text.RegularExpressions.Regex.Matches(sql, @"probe_\d{4}_x*",
                        System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Value);
                    Assert.Equal(batch.Where(m => m.DeviceId == id).Select(m => m.IngestionKey), keys);
                }
                _output.WriteLine($"BENCH rows={batch.Length} devices={devices} grouped={grouped} requests={requests.Count} statements={statements.Length}");
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await server.StopAsync(shutdown.Token);
        }
    }

    /// <summary>窗口关闭后，异步子任务中已继承的上下文不得继续创建采样集合或上报迟到计数。</summary>
    [Fact]
    public async Task RemoteDeviceGrouping_DiagnosticsExpireInInheritedContexts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var window = new SonnetDbWriteWindow();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task InFlightAsync()
        {
            var batch = SonnetDbWriteWindow.BeginBatch(true, true, 128, "grouped");
            started.TrySetResult();
            await resume.Task.WaitAsync(timeout.Token);
            Assert.NotNull(batch);
            batch.Complete(4, 2, 4, true);
            Assert.Null(SonnetDbWriteWindow.BeginBatch(true, true, 128, "grouped"));
        }
        var pending = InFlightAsync();
        await started.Task.WaitAsync(timeout.Token);
        window.Dispose();
        resume.SetResult();
        await pending.WaitAsync(timeout.Token);
        var logger = new WriteLogger();
        window.Flush(logger, 30);
        Assert.Empty(logger.Messages);
    }

    private sealed class WriteLogger : ILogger
    {
        internal List<string> Messages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => Messages.Add(formatter(state, exception));
    }

    /// <summary>列类型变化时复核当前定义。重放命中写入毫秒内的摄取键后不再进行全表核验。</summary>
    [Fact]
    public async Task StoreTelemetryBatch_ChangedSchemaAndReplay_RechecksTypeAndBoundsKeyLookup()
    {
        var timestamp = new DateTime(2026, 12, 14, 3, 0, 0, DateTimeKind.Utc).AddTicks(12345);
        var milliseconds = new DateTimeOffset(timestamp).ToUnixTimeMilliseconds();
        var requests = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapGet("/v1/db", () => Results.Json(new { databases = new[] { "telemetry" } }));
        server.MapPost("/v1/db/telemetry/sql", async (HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync<System.Text.Json.JsonElement>(context.RequestAborted);
            var sql = request.GetProperty("sql").GetString()!;
            requests.Enqueue(sql);
            if (sql.StartsWith("DESCRIBE MEASUREMENT", StringComparison.Ordinal))
            {
                var type = requests.Count == 1 ? "FLOAT" : "STRING";
                return Results.Text($$"""
                    {"type":"meta","columns":["column_name","column_type","data_type"]}
                    ["temperature","field","{{type}}"]
                    ["__iotsharp_ingestion_key","field","STRING"]
                    {"type":"end","rowCount":2,"recordsAffected":-1}
                    """, "application/x-ndjson");
            }
            if (sql.StartsWith("INSERT INTO", StringComparison.Ordinal))
                return Results.Text("""{"type":"end","rowCount":0,"recordsAffected":1}""", "application/x-ndjson");
            if (sql.StartsWith("SELECT time", StringComparison.Ordinal))
                return Results.Text($$"""
                    {"type":"meta","columns":["time"]}
                    [{{milliseconds}}]
                    {"type":"end","rowCount":1,"recordsAffected":-1}
                    """, "application/x-ndjson");
            return Results.BadRequest();
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await server.StartAsync(timeout.Token);
        try
        {
            var settings = new AppSettings
            {
                ConnectionStrings = new Dictionary<string, string>
                {
                    ["TelemetryStorage"] = $"Data Source=sonnetdb+{server.Urls.Single()}/telemetry;Protocol=Rest;Timeout=2"
                }
            };
            var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
            var message = CreatePayload(Guid.NewGuid(), timestamp, new() { ["temperature"] = "sensor-offline" });
            message.IngestionKey = "sonnetmq:telemetry:test:140";
            using var recovery = SonnetDbWriteRecovery.Enable();
            var first = await storage.StoreTelemetryBatchAsync(new[] { message });
            message.IsRecoveryReplay = true;
            var replay = await storage.StoreTelemetryBatchAsync(new[] { message });
            Assert.Equal(1, first.WrittenRows);
            Assert.Equal(0, replay.WrittenRows);
            Assert.True(message.StorageAlreadyCommitted);
            Assert.Collection(requests,
                sql => Assert.StartsWith("DESCRIBE MEASUREMENT", sql),
                sql => Assert.StartsWith("DESCRIBE MEASUREMENT", sql),
                sql => Assert.StartsWith("INSERT INTO", sql),
                sql =>
                {
                    Assert.Contains($"time >= {milliseconds} AND time < {milliseconds + 1} AND", sql);
                    Assert.Contains(message.IngestionKey, sql);
                });
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await server.StopAsync(shutdown.Token);
        }
    }

    /// <summary>原列和字符串后缀列均为数值时，只提交冲突消息之前的完整前缀。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StoreTelemetryBatch_TypeConflict_ReportsExactIndexAfterConfirmedPrefix(int index)
    {
        var storage = CreateStorage("TelemetryData");
        var deviceId = Guid.NewGuid();
        var timestamp = new DateTime(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);
        var seed = await storage.StoreTelemetryAsync(CreatePayload(deviceId, timestamp.AddSeconds(-1),
            new() { ["temperature"] = 20.5, ["temperature_string"] = 10.0 }));
        Assert.True(seed.result);
        PlayloadData[] messages =
        [
            CreatePayload(deviceId, timestamp, new() { ["temperature"] = 21.5 }),
            CreatePayload(deviceId, timestamp.AddSeconds(1), new() { ["temperature"] = 22.5 }),
            CreatePayload(deviceId, timestamp.AddSeconds(2), new() { ["temperature"] = 23.5 })
        ];
        messages[index].MsgBody["temperature"] = "invalid-temperature";
        messages[index].MsgBody["humidity"] = 50L;

        using var recovery = SonnetDbWriteRecovery.Enable();
        var error = await Assert.ThrowsAsync<TelemetryFieldConflictException>(
            () => ((IStorage)storage).StoreTelemetryBatchAsync(messages));

        Assert.Equal(index, error.MessageIndex);
        Assert.Equal(deviceId, error.DeviceId);
        Assert.Equal("temperature", error.FieldName);
        Assert.Equal("type_mismatch:String->Double", error.Reason);
        Assert.DoesNotContain("invalid-temperature", error.Message);
        var history = await storage.LoadTelemetryAsync(deviceId, "temperature,humidity",
            timestamp, timestamp.AddSeconds(3), TimeSpan.Zero, Aggregate.None);
        Assert.Equal(messages.Take(index).Select(message => message.ts), history.Select(point => point.DateTime));
    }

    /// <summary>队列 JSON 中，纯嵌套消息和混合消息都应按规则侧的精确原文入库。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoreTelemetryBatch_QueuedObjectAndArray_PreserveOriginalJson(bool mixed)
    {
        const string nested = """{ "voltage": 1.2300, "text": "\u4e00\n" }""";
        const string array = """[ 1, null, { "status": true } ]""";
        var raw = "{\"status\":" + nested + ",\"samples\":" + array
            + (mixed ? ",\"temperature\":21.5,\"enabled\":true,\"label\":\"online\",\"missing\":null" : "") + "}";
        var body = JsonSerializer.Deserialize<Dictionary<string, object>>(raw, IoTSharp.Extensions.JsonOptions.Default)!;
        var device = Guid.NewGuid();
        var timestamp = new DateTime(2026, 12, 9, 11, 59, 47, DateTimeKind.Utc);
        var message = CreatePayload(device, timestamp, body);
        message.IngestionKey = "sonnetmq:telemetry:test:22";
        var storage = CreateStorage("TelemetryData");
        using var recovery = SonnetDbWriteRecovery.Enable();

        var report = await storage.StoreTelemetryBatchAsync(new[] { message });
        var stored = (await storage.GetTelemetryLatest(device)).ToDictionary(row => row.KeyName, row => row.Value);
        var ruleValues = message.ToDictionary();

        Assert.True(report.IsComplete);
        Assert.Equal(1, report.WrittenRows);
        Assert.Equal(mixed ? 5 : 2, report.TelemetryValueCount);
        Assert.Equal(0, report.SkippedTelemetryValueCount);
        Assert.Equal(nested, stored["status"]);
        Assert.Equal(array, stored["samples"]);
        Assert.Equal(ruleValues.Count, stored.Count);
        Assert.All(ruleValues, pair => Assert.Equal(pair.Value, stored[pair.Key]));
    }

    /// <summary>已有整数测点收到有效字符串时复用后缀列。空值不覆盖历史值，同条消息的零和布尔值正常写入。</summary>
    [Fact]
    public async Task StoreTelemetry_TypeSuffix_ReusesStringColumnAndIgnoresMissingValues()
    {
        var storage = CreateStorage("TelemetryData");
        var device = Guid.NewGuid();
        var time = new DateTime(2026, 12, 17, 1, 0, 0, DateTimeKind.Utc);
        var seed = await storage.StoreTelemetryAsync(CreatePayload(device, time, new() { ["tmp_value"] = 23L }));
        Assert.True(seed.result);

        var text = CreatePayload(device, time.AddSeconds(1), new() { ["tmp_value"] = "offline" });
        Assert.True((await storage.StoreTelemetryAsync(text)).result);
        Assert.Equal("offline", Assert.Single(await storage.GetTelemetryLatest(device, "tmp_value_string")).Value);
        Assert.Equal("offline", text.MsgBody["tmp_value"]);

        var mixed = JsonSerializer.Deserialize<Dictionary<string, object>>(
            """{"tmp_value":"online","mem_Total":null,"mem_UsedRate":null,"enabled":false,"count":0}""")!;
        using var recovery = SonnetDbWriteRecovery.Enable();
        var report = await storage.StoreTelemetryBatchAsync(new[]
        {
            CreatePayload(device, time.AddSeconds(2), mixed),
            CreatePayload(device, time.AddSeconds(3), new() { ["tmp_value"] = "", ["enabled"] = true }),
            CreatePayload(device, time.AddSeconds(4), new() { ["tmp_value"] = " \t", ["enabled"] = false }),
            CreatePayload(device, time.AddSeconds(5), new() { ["tmp_value"] = null!, ["extra"] = 0L })
        });

        Assert.True(report.IsComplete);
        Assert.Equal(4, report.WrittenRows);
        Assert.Equal(6, report.TelemetryValueCount);
        Assert.Equal(0, report.SkippedTelemetryValueCount);
        var latest = (await storage.GetTelemetryLatest(device)).ToDictionary(row => row.KeyName);
        Assert.Equal(5, latest.Count);
        Assert.Equal(23L, latest["tmp_value"].Value);
        Assert.Equal(time, latest["tmp_value"].DateTime);
        Assert.Equal("online", latest["tmp_value_string"].Value);
        Assert.Equal(time.AddSeconds(2), latest["tmp_value_string"].DateTime);
        Assert.Equal(0.0, latest["count"].Value);
        Assert.False(Assert.IsType<bool>(latest["enabled"].Value));
        Assert.Equal(0L, latest["extra"].Value);
    }

    /// <summary>只含空指标的队列消息必须实际写入摄取键，不能凭空字段集合判定成功。</summary>
    [Fact]
    public async Task EmptyTelemetry_WritesOnlyMarkerAndVerifiesExactIdentity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var storage = CreateStorage("TelemetryData");
        var message = CreatePayload(Guid.NewGuid(), DateTime.UnixEpoch.AddSeconds(1),
            new() { ["QRPayDevice_Message"] = "", ["missing"] = null! });
        message.IngestionKey = "sonnetmq:telemetry:test:2148791383";
        var result = await storage.StoreTelemetryBatchAsync(new[] { message });
        Assert.Equal(1, result.WrittenRows);
        Assert.Equal(0, result.TelemetryValueCount);
        Assert.Empty(await storage.GetTelemetryLatest(message.DeviceId));
        Assert.True(await storage.VerifyStoredBatchAsync([message], deadline.Token));
        message.IngestionKey += "X";
        Assert.False(await storage.VerifyStoredBatchAsync([message], deadline.Token));
    }

    /// <summary>模拟进程重启后首次读表，确认单表和多表按同一规则写入，原消息仍可用于核验。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptEncoding_UsesExistingTypesAndVerifiesStoredSuffix(bool multi)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var device = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var time = new DateTime(2026, 12, 17, 7, 0, 0, DateTimeKind.Utc);
        var seed = CreatePayload(device, time, new() { ["tmp_value"] = 23L, ["status"] = "online" });
        Assert.True((await CreateStorage("TelemetryData").StoreTelemetryAsync(seed)).result);
        var message = CreatePayload(device, time.AddSeconds(1), new()
        {
            ["tmp_value"] = "offline", ["tmp_value_string"] = null!, ["status"] = false,
            ["mem_Total"] = null!, ["mem_UsedRate"] = " "
        });
        message.IngestionKey = "sonnetmq:telemetry:test:2148489204";
        var storage = CreateStorage("TelemetryData");
        SonnetDbPointReceiptBatch Encode() => Assert.Single(multi
            ? SonnetDbReceiptEncoder.EncodeMulti("db", storage.GetMeasurement, tenant, [message], storage)
            : SonnetDbReceiptEncoder.Encode("db", storage.GetMeasurement(device), tenant, [message], storage));

        var encoded = Encode();
        using var body = JsonDocument.Parse(encoded.Payload);
        var fields = body.RootElement.GetProperty("points")[0].GetProperty("fields");
        Assert.Equal(3, fields.EnumerateObject().Count());
        Assert.Equal("offline", fields.GetProperty("tmp_value_string").GetString());
        Assert.False(fields.GetProperty("status_boolean").GetBoolean());
        Assert.Equal(message.IngestionKey, fields.GetProperty("__iotsharp_ingestion_key").GetString());
        Assert.True((await storage.StoreTelemetryAsync(message)).result);
        Assert.Equal(encoded.PayloadSha256, Encode().PayloadSha256);
        Assert.True(await storage.VerifyStoredBatchAsync([message], deadline.Token));
        Assert.Null(message.MsgBody["tmp_value_string"]);
        message.MsgBody["tmp_value"] = "different";
        Assert.False(await storage.VerifyStoredBatchAsync([message], deadline.Token));
    }

    /// <summary>嵌套字段与数值列不兼容时，保留原数值和嵌套 JSON 原文，同时写入同一消息的其他字段。</summary>
    [Fact]
    public async Task StoreTelemetryBatch_QueuedObjectInNumericColumn_WritesRawJsonToStringColumn()
    {
        var storage = CreateStorage("TelemetryData");
        var device = Guid.NewGuid();
        var timestamp = new DateTime(2026, 12, 9, 11, 59, 47, DateTimeKind.Utc);
        var first = CreatePayload(device, timestamp, new() { ["status"] = 2.0, ["temperature"] = 20.0 });
        var body = JsonSerializer.Deserialize<Dictionary<string, object>>(
            """{"status":{"code":2},"temperature":21.5}""", IoTSharp.Extensions.JsonOptions.Default)!;
        var conflict = CreatePayload(device, timestamp.AddSeconds(1), body);
        conflict.IngestionKey = "sonnetmq:telemetry:test:24";
        using var recovery = SonnetDbWriteRecovery.Enable();
        var report = await storage.StoreTelemetryBatchAsync(new[] { first, conflict });

        Assert.True(report.IsComplete);
        Assert.Equal(2, report.WrittenRows);
        var latest = (await storage.GetTelemetryLatest(device, "status,status_string,temperature"))
            .ToDictionary(row => row.KeyName);
        Assert.Equal(2.0, latest["status"].Value);
        Assert.Equal(timestamp, latest["status"].DateTime);
        Assert.Equal("""{"code":2}""", latest["status_string"].Value);
        Assert.Equal(21.5, latest["temperature"].Value);
        Assert.Equal(conflict.ts, latest["temperature"].DateTime);
    }

    /// <summary>保留字段不能充当设备数据，尤其不能让第一条消息以非字符串类型创建内部摄取键。</summary>
    [Theory]
    [InlineData("Time")]
    [InlineData("__iotsharp_ingestion_key")]
    public async Task StoreTelemetryBatch_ReservedField_DoesNotPoisonMeasurement(string field)
    {
        var storage = CreateStorage("TelemetryData");
        var deviceId = Guid.NewGuid();
        var timestamp = new DateTime(2026, 12, 14, 2, 0, 0, DateTimeKind.Utc);
        var bad = CreatePayload(deviceId, timestamp, new() { [field] = 42L });
        var good = CreatePayload(deviceId, timestamp.AddSeconds(1), new() { ["temperature"] = 21.5 });
        good.IngestionKey = "sonnetmq:telemetry:test:15";
        using var recovery = SonnetDbWriteRecovery.Enable();
        var error = await Assert.ThrowsAsync<TelemetryFieldConflictException>(
            () => storage.StoreTelemetryBatchAsync(new[] { bad, good }));
        Assert.Equal(0, error.MessageIndex);
        Assert.Equal(field, error.FieldName);
        Assert.Equal("reserved_field", error.Reason);
        var report = await storage.StoreTelemetryBatchAsync(new[] { good });
        Assert.True(report.IsComplete);
        Assert.Equal(1, report.WrittenRows);
    }

    /// <summary>验证 StoreTelemetryBatch_InterleavedFieldsAndDuplicateTimestamps_PreserveEnqueueOrder 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryBatch_InterleavedFieldsAndDuplicateTimestamps_PreserveEnqueueOrder()
    {
        var device = Guid.NewGuid();
        var otherDevice = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var timestamp = new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);
        var seed = await storage.StoreTelemetryAsync(CreatePayload(device, timestamp.AddSeconds(-1), new()
        {
            ["temperature"] = 0.0,
            ["humidity"] = 60L,
        }));
        Assert.True(seed.result);
        PlayloadData[] messages =
        [
            CreatePayload(device, timestamp, new() { ["temperature"] = 100.0 }),
            CreatePayload(device, timestamp, new() { ["humidity"] = 61L, ["temperature"] = 101.0 }),
            CreatePayload(otherDevice, timestamp.AddMilliseconds(1), new() { ["temperature"] = 5.0 }),
            CreatePayload(device, timestamp, new() { ["temperature"] = 102.0 }),
        ];

        using var recovery = SonnetDbWriteRecovery.Enable();
        var report = await storage.StoreTelemetryBatchAsync(messages);
        var history = await storage.LoadTelemetryAsync(device, "temperature", timestamp, timestamp.AddSeconds(1), TimeSpan.Zero, Aggregate.None);
        var other = await storage.GetTelemetryLatest(otherDevice, "temperature");

        Assert.True(report.IsComplete);
        Assert.Equal(4, report.BatchCount);
        Assert.Equal(4, report.WrittenRows);
        // SQL 查询合并同一序列同一毫秒内的点，以最后追加的值为准。
        var latestAtTimestamp = Assert.Single(history);
        Assert.Equal(102.0, latestAtTimestamp.Value);
        Assert.Equal(timestamp, latestAtTimestamp.DateTime);
        Assert.Equal(timestamp.AddMilliseconds(1), Assert.Single(other).DateTime);
    }

    /// <summary>验证 LatestAndGroupedQueries_PreserveSparseOutOfOrderValues 对应的测试场景。</summary>
    [Fact]
    public async Task LatestAndGroupedQueries_PreserveSparseOutOfOrderValues()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 10, 16, 0, 0, 0, DateTimeKind.Utc);
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(20), new Dictionary<string, object> { ["temperature"] = 30.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(10), new Dictionary<string, object> { ["temperature"] = 10.0, ["humidity"] = 60L }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(70), new Dictionary<string, object> { ["humidity"] = 80L }));

        var latest = await storage.GetTelemetryLatest(deviceId, "temperature,humidity");
        Assert.Equal(30.0, latest.Single(x => x.KeyName == "temperature").Value);
        Assert.Equal(begin.AddSeconds(20), latest.Single(x => x.KeyName == "temperature").DateTime);
        Assert.Equal(80L, latest.Single(x => x.KeyName == "humidity").Value);
        var aggregates = await storage.LoadTelemetryAsync(deviceId, "temperature,humidity", begin, begin.AddMinutes(2), TimeSpan.FromMinutes(1), Aggregate.Mean);
        Assert.Contains(aggregates, x => x.KeyName == "temperature" && Equals(x.Value, 20.0) && x.DateTime == begin.AddMinutes(1));
        Assert.Contains(aggregates, x => x.KeyName == "humidity" && Equals(x.Value, 60L) && x.DateTime == begin.AddMinutes(1));
        Assert.Contains(aggregates, x => x.KeyName == "humidity" && Equals(x.Value, 80L) && x.DateTime == begin.AddMinutes(2));
    }

    /// <summary>验证 StoreTelemetryAsync_WhenUsingSonnetDB_CreatesOneMeasurementPerDevice 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryAsync_WhenUsingSonnetDB_CreatesOneMeasurementPerDevice()
    {
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");

        var resultA = await storage.StoreTelemetryAsync(CreatePayload(deviceA, 22.5));
        var resultB = await storage.StoreTelemetryAsync(CreatePayload(deviceB, 31.75));

        Assert.True(resultA.result);
        Assert.True(resultB.result);
        Assert.True(MeasurementHasRows($"TelemetryData_{deviceA:N}"));
        Assert.True(MeasurementHasRows($"TelemetryData_{deviceB:N}"));

        var latestA = await storage.GetTelemetryLatest(deviceA, "temperature");
        var latestB = await storage.GetTelemetryLatest(deviceB, "temperature");

        Assert.Equal(22.5, Assert.Single(latestA).Value);
        Assert.Equal(31.75, Assert.Single(latestB).Value);
    }

    /// <summary>验证 StoreTelemetryAsync_WhenPayloadAddsNewKeys_EvolvesMeasurementSchema 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryAsync_WhenPayloadAddsNewKeys_EvolvesMeasurementSchema()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");

        var first = await storage.StoreTelemetryAsync(CreatePayload(deviceId, new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc), new Dictionary<string, object>
        {
            ["temperature"] = 22.5
        }));
        var second = await storage.StoreTelemetryAsync(CreatePayload(deviceId, new DateTime(2026, 6, 12, 1, 1, 0, DateTimeKind.Utc), new Dictionary<string, object>
        {
            ["temperature"] = 23.5,
            ["humidity"] = 61L
        }));

        Assert.True(first.result);
        Assert.True(second.result);

        var latest = await storage.GetTelemetryLatest(deviceId);
        Assert.Contains(latest, x => x.KeyName == "temperature" && Equals(23.5, x.Value));
        Assert.Contains(latest, x => x.KeyName == "humidity" && Equals(61L, x.Value));
    }

    /// <summary>封装 LoadTelemetryAsync_WhenUsingSonnetDB_ReturnsHistoryAndAggregates 使用的测试辅助逻辑。</summary>
    [Fact]
    public async Task LoadTelemetryAsync_WhenUsingSonnetDB_ReturnsHistoryAndAggregates()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);

        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddMinutes(0), new Dictionary<string, object> { ["temperature"] = 20.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddMinutes(1), new Dictionary<string, object> { ["temperature"] = 22.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddMinutes(3), new Dictionary<string, object> { ["temperature"] = 30.0 }));

        var history = await storage.LoadTelemetryAsync(deviceId, "temperature", begin, begin.AddMinutes(4), TimeSpan.Zero, Aggregate.None);
        var aggregate = await storage.LoadTelemetryAsync(deviceId, "temperature", begin, begin.AddMinutes(4), TimeSpan.FromMinutes(2), Aggregate.Mean);

        Assert.Equal(new[] { 20.0, 22.0, 30.0 }, history.Select(x => (double)x.Value).OrderBy(x => x).ToArray());
        Assert.Contains(aggregate, x => x.KeyName == "temperature" && Equals(21.0, x.Value));
        Assert.Contains(aggregate, x => x.KeyName == "temperature" && Equals(30.0, x.Value));
    }

    /// <summary>封装 LoadTelemetryAsync_WhenUsingMedian_DelegatesToSonnetDbMedian 使用的测试辅助逻辑。</summary>
    [Fact]
    public async Task LoadTelemetryAsync_WhenUsingMedian_DelegatesToSonnetDbMedian()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);

        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(0), new Dictionary<string, object> { ["temperature"] = 10.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(10), new Dictionary<string, object> { ["temperature"] = 20.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddSeconds(20), new Dictionary<string, object> { ["temperature"] = 30.0 }));

        var aggregate = await storage.LoadTelemetryAsync(deviceId, "temperature", begin, begin.AddMinutes(1), TimeSpan.FromMinutes(1), Aggregate.Median);
        var point = Assert.Single(aggregate);

        Assert.Equal("temperature", point.KeyName);
        Assert.Equal(DataType.Double, point.DataType);
        Assert.InRange((double)point.Value, 18.0, 22.0);
    }

    /// <summary>验证 StoreTelemetryBatchAsync_WhenUsingSonnetDB_WritesRowsInBulk 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryBatchAsync_WhenUsingSonnetDB_WritesRowsInBulk()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);
        var messages = Enumerable.Range(0, 5)
            .Select(i => CreatePayload(deviceId, begin.AddMinutes(i), new Dictionary<string, object>
            {
                ["temperature"] = 20.0 + i,
                ["humidity"] = 60L + i
            }))
            .ToArray();

        var report = await storage.StoreTelemetryBatchAsync(messages);
        var history = await storage.LoadTelemetryAsync(deviceId, "temperature", begin, begin.AddMinutes(5), TimeSpan.Zero, Aggregate.None);
        var latest = await storage.GetTelemetryLatest(deviceId, "temperature,humidity");

        Assert.True(report.IsComplete);
        Assert.Equal(5, report.MessageCount);
        Assert.Equal(1, report.BatchCount);
        Assert.Equal(5, report.WrittenRows);
        Assert.Equal(10, report.TelemetryValueCount);
        Assert.Equal(0, report.SkippedTelemetryValueCount);
        Assert.Equal(5, history.Count);
        Assert.Contains(latest, x => x.KeyName == "temperature" && Equals(24.0, x.Value));
        Assert.Contains(latest, x => x.KeyName == "humidity" && Equals(64L, x.Value));
    }

    /// <summary>时间戳相同及旧消息重放时重建时间戳，都按原始摄取键去重。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task StoreTelemetryBatchAsync_WithSameIngestionKey_DoesNotDuplicateThePoint(int retryOffsetMilliseconds)
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var timestamp = new DateTime(2026, 6, 12, 2, 0, 0, DateTimeKind.Utc);
        var first = CreatePayload(deviceId, timestamp, new Dictionary<string, object>
        {
            ["temperature"] = 20.5
        });
        first.IngestionKey = "sonnetmq:telemetry:test:100";
        var retry = CreatePayload(deviceId, timestamp.AddMilliseconds(retryOffsetMilliseconds), new Dictionary<string, object>
        {
            ["temperature"] = 20.5
        });
        retry.IngestionKey = first.IngestionKey;
        retry.IsRecoveryReplay = true;

        var firstReport = await storage.StoreTelemetryBatchAsync(new[] { first });
        var retryReport = await storage.StoreTelemetryBatchAsync(new[] { retry });
        var history = await storage.LoadTelemetryAsync(
            deviceId,
            "temperature",
            timestamp.AddSeconds(-1),
            timestamp.AddSeconds(1),
            TimeSpan.Zero,
            Aggregate.None);
        var latest = await storage.GetTelemetryLatest(deviceId);

        Assert.True(firstReport.IsComplete);
        Assert.True(retryReport.IsComplete);
        Assert.Equal(1, firstReport.WrittenRows);
        Assert.Equal(0, retryReport.WrittenRows);
        Assert.True(retry.StorageAlreadyCommitted);
        Assert.Single(history);
        Assert.Contains(latest, item => item.KeyName == "temperature" && Equals(20.5, item.Value));
        Assert.DoesNotContain(latest, item => item.KeyName == "__iotsharp_ingestion_key");
    }

    /// <summary>验证 StoreTelemetryBatchAsync_WithDifferentIngestionKeys_PreservesSameTimestampPoints 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryBatchAsync_WithDifferentIngestionKeys_PreservesSameTimestampPoints()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var timestamp = new DateTime(2026, 6, 12, 2, 1, 0, DateTimeKind.Utc);
        var first = CreatePayload(deviceId, timestamp, new Dictionary<string, object>
        {
            ["temperature"] = 20.5
        });
        first.IngestionKey = "sonnetmq:telemetry:test:101";
        var second = CreatePayload(deviceId, timestamp, new Dictionary<string, object>
        {
            ["temperature"] = 21.5
        });
        second.IngestionKey = "sonnetmq:telemetry:test:102";

        var report = await storage.StoreTelemetryBatchAsync(new[] { first, second });
        var latest = await storage.GetTelemetryLatest(deviceId, "temperature");

        Assert.True(report.IsComplete);
        Assert.Equal(2, report.WrittenRows);
        Assert.Equal(21.5, Assert.Single(latest).Value);
    }

    /// <summary>验证 StoreTelemetryBatchAsync_WhenLongFieldReceivesDouble_PromotesFieldWithoutFailingBatch 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryBatchAsync_WhenLongFieldReceivesDouble_PromotesFieldWithoutFailingBatch()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);

        var seed = await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin, new Dictionary<string, object>
        {
            ["temperature"] = 20.0,
            ["file_msgqueue_size"] = 10L
        }));

        var report = await storage.StoreTelemetryBatchAsync(new[]
        {
            CreatePayload(deviceId, begin.AddMinutes(1), new Dictionary<string, object>
            {
                ["temperature"] = 21.0,
                ["file_msgqueue_size"] = 10.5
            })
        });
        var result = await ((IStorage)storage).StoreTelemetryBatchAsync(new[]
        {
            CreatePayload(deviceId, begin.AddMinutes(2), new Dictionary<string, object>
            {
                ["temperature"] = 22.0,
                ["file_msgqueue_size"] = 11.5
            })
        });
        var latest = await storage.GetTelemetryLatest(deviceId, "temperature,file_msgqueue_size");

        Assert.True(seed.result);
        Assert.True(report.IsComplete);
        Assert.Equal(1, report.WrittenRows);
        Assert.Equal(2, report.TelemetryValueCount);
        Assert.Equal(0, report.SkippedTelemetryValueCount);
        Assert.True(result.Result);
        Assert.Contains(latest, x => x.KeyName == "temperature" && Equals(22.0, x.Value));
        Assert.Contains(latest, x => x.KeyName == "file_msgqueue_size" && Equals(11.5, x.Value));
    }

    /// <summary>验证 StoreTelemetryAsync_WhenSchemaCacheLimitIsExceeded_ReloadsEvictedMeasurementSchema 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryAsync_WhenSchemaCacheLimitIsExceeded_ReloadsEvictedMeasurementSchema()
    {
        var deviceA = Guid.NewGuid();
        var deviceB = Guid.NewGuid();
        var deviceC = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData", _root, schemaCacheLimit: 2);
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);

        await storage.StoreTelemetryAsync(CreatePayload(deviceA, begin, new Dictionary<string, object> { ["temperature"] = 20.0 }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceB, begin, new Dictionary<string, object> { ["humidity"] = 61L }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceC, begin, new Dictionary<string, object> { ["voltage"] = 12.5 }));
        var result = await storage.StoreTelemetryAsync(CreatePayload(deviceA, begin.AddMinutes(1), new Dictionary<string, object> { ["temperature"] = 21.0 }));

        var latest = await storage.GetTelemetryLatest(deviceA, "temperature");

        Assert.True(result.result);
        Assert.Equal(21.0, Assert.Single(latest).Value);
    }

    /// <summary>封装 GetTelemetryLatest_WhenFieldsAreSparse_ReturnsLatestValuePerField 使用的测试辅助逻辑。</summary>
    [Fact]
    public async Task GetTelemetryLatest_WhenFieldsAreSparse_ReturnsLatestValuePerField()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);

        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin, new Dictionary<string, object>
        {
            ["temperature"] = 20.0,
            ["humidity"] = 61L
        }));
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, begin.AddMinutes(1), new Dictionary<string, object>
        {
            ["temperature"] = 21.0
        }));

        var latest = await storage.GetTelemetryLatest(deviceId, "temperature,humidity");

        Assert.Contains(latest, x => x.KeyName == "temperature" && Equals(21.0, x.Value));
        Assert.Contains(latest, x => x.KeyName == "humidity" && Equals(61L, x.Value));
    }

    /// <summary>验证 CheckTelemetryStorage_WhenUsingSonnetDB_RunsQueryProbe 对应的测试条件和结果。</summary>
    [Fact]
    public async Task CheckTelemetryStorage_WhenUsingSonnetDB_RunsQueryProbe()
    {
        var storage = CreateStorage("TelemetryData");

        Assert.True(await storage.CheckTelemetryStorage());
    }

    /// <summary>
    /// 固定 IoTSharp 遥测容量基线的计算口径，避免只记录引擎吞吐而缺少平台侧可复核的容量指标。
    /// </summary>
    [Fact]
    public async Task CapacitySmoke_WhenUsingEmbeddedSonnetDB_ReportsBytesPerTelemetryValue()
    {
        const int deviceCount = 20;
        const int sampleCount = 50;
        const int fieldCount = 4;

        var storage = CreateStorage("TelemetryData");
        var begin = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);
        var deviceIds = Enumerable.Range(0, deviceCount)
            .Select(_ => Guid.NewGuid())
            .ToArray();
        var messages = new List<PlayloadData>(deviceCount * sampleCount);

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var device in deviceIds)
        {
            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            for (var sample = 0; sample < sampleCount; sample++)
            {
                messages.Add(CreatePayload(device, begin.AddSeconds(sample), new Dictionary<string, object>
                {
                    ["temperature"] = 20.0 + sample % 10,
                    ["humidity"] = 60L + sample % 20,
                    ["voltage"] = 220.0 + sample * 0.1,
                    ["running"] = sample % 2 == 0
                }));
            }
        }

        var report = await storage.StoreTelemetryBatchAsync(messages);
        var backupDirectory = _root + "-capacity-backup";
        try
        {
            var backup = storage.CreateBackup(backupDirectory);
            var telemetryValueCount = deviceCount * sampleCount * fieldCount;
            var bytesPerTelemetryValue = (double)backup.TotalBytes / telemetryValueCount;

            _output.WriteLine($"SonnetDB capacity smoke: messages={messages.Count}, values={telemetryValueCount}, backupBytes={backup.TotalBytes}, bytesPerValue={bytesPerTelemetryValue:F2}, files={backup.FileCount}, measurements={backup.MeasurementCount}, segments={backup.SegmentCount}");

            Assert.True(report.IsComplete);
            Assert.Equal(messages.Count, report.MessageCount);
            Assert.Equal(messages.Count, report.WrittenRows);
            Assert.Equal(telemetryValueCount, report.TelemetryValueCount);
            Assert.Equal(0, report.SkippedTelemetryValueCount);
            Assert.True(backup.TotalBytes > 0);
            Assert.Equal(deviceCount, backup.MeasurementCount);
            Assert.InRange(bytesPerTelemetryValue, 0.01, 4096.0);
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            TryDeleteDirectory(backupDirectory);
        }
    }

    /// <summary>验证 BackupRestoreAndReplay_WhenUsingEmbeddedSonnetDB_PreserveTelemetry 对应的测试场景。</summary>
    [Fact]
    public async Task BackupRestoreAndReplay_WhenUsingEmbeddedSonnetDB_PreserveTelemetry()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var timestamp = new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc);
        await storage.StoreTelemetryAsync(CreatePayload(deviceId, timestamp, new Dictionary<string, object>
        {
            ["temperature"] = 22.5,
            ["humidity"] = 61L
        }));

        var backupDirectory = _root + "-backup";
        var restoreDirectory = _root + "-restored";
        try
        {
            var backup = storage.CreateBackup(backupDirectory, includeFullTextIndexes: false);
            var verification = storage.VerifyBackup(backupDirectory);
            var dryRun = storage.RestoreDryRun(backupDirectory, restoreDirectory);
            var restore = storage.Restore(backupDirectory, restoreDirectory);
            var replay = await storage.ReplayFailureAsync(deviceId, "temperature,humidity", timestamp.AddMinutes(-1), timestamp.AddMinutes(1));

            Assert.True(backup.FileCount > 0);
            Assert.True(backup.MeasurementCount >= 1);
            Assert.True(backup.CheckpointLsn > 0);
            Assert.True(File.Exists(Path.Combine(backupDirectory, BackupManifest.FileName)));
            Assert.False(File.Exists(Path.Combine(backupDirectory, "iotsharp-sonnetdb-telemetry.backup.json")));
            Assert.True(verification.IsValid);
            Assert.True(dryRun.IsValid);
            Assert.True(restore.FileCount > 0);
            Assert.Equal(backup.CheckpointLsn, restore.CheckpointLsn);
            Assert.Equal(2, replay.PointCount);
            Assert.Contains("temperature", replay.Fields);
            Assert.Contains("humidity", replay.Fields);

            var restoredStorage = CreateStorage("TelemetryData", restoreDirectory);
            var latest = await restoredStorage.GetTelemetryLatest(deviceId);
            Assert.Contains(latest, x => x.KeyName == "temperature" && Equals(22.5, x.Value));
            Assert.Contains(latest, x => x.KeyName == "humidity" && Equals(61L, x.Value));
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            TryDeleteDirectory(backupDirectory);
            TryDeleteDirectory(restoreDirectory);
        }
    }

    /// <summary>封装 CreateStorage 使用的测试辅助逻辑。</summary>
    private SonnetDBStorage CreateStorage(string measurementPrefix)
        => CreateStorage(measurementPrefix, _root);

    /// <summary>封装 CreateStorage 使用的测试辅助逻辑。</summary>
    private static SonnetDBStorage CreateStorage(string measurementPrefix, string root, int? schemaCacheLimit = null)
    {
        var telemetryStorage = $"Data Source={root};Measurement={measurementPrefix};AutoCreate=true";
        // 根据当前测试条件选择对应的验证路径。
        if (schemaCacheLimit.HasValue)
        {
            telemetryStorage += $";SchemaCacheLimit={schemaCacheLimit.Value}";
        }

        var settings = new AppSettings
        {
            ConnectionStrings = new Dictionary<string, string>
            {
                ["TelemetryStorage"] = telemetryStorage
            }
        };

        return new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
    }

    /// <summary>封装 CreatePayload 使用的测试辅助逻辑。</summary>
    private static PlayloadData CreatePayload(Guid deviceId, double temperature)
    {
        return CreatePayload(deviceId, new DateTime(2026, 6, 12, 1, 0, 0, DateTimeKind.Utc), new Dictionary<string, object>
        {
            ["temperature"] = temperature
        });
    }

    /// <summary>封装 CreatePayload 使用的测试辅助逻辑。</summary>
    private static PlayloadData CreatePayload(Guid deviceId, DateTime timestamp, Dictionary<string, object> values)
    {
        return new PlayloadData
        {
            DeviceId = deviceId,
            ts = timestamp,
            DataSide = DataSide.ClientSide,
            DataCatalog = DataCatalog.TelemetryData,
            MsgBody = values
        };
    }

    /// <summary>验证 MeasurementHasRows 对应的测试场景。</summary>
    private bool MeasurementHasRows(string measurement)
    {
        using var connection = new SndbConnection($"Data Source={_root}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT time, temperature FROM \"{measurement}\"";
        try
        {
            using var reader = command.ExecuteReader();
            return reader.Read();
        }
        // 捕获预期异常，继续完成当前测试的清理和断言。
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>封装 TryDeleteDirectory 使用的测试辅助逻辑。</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            // 根据当前测试条件选择对应的验证路径。
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        // 捕获预期异常，继续完成当前测试的清理和断言。
        catch
        {
        }
    }
}
