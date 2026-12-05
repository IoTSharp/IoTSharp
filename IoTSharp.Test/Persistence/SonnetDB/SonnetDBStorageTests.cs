using IoTSharp.Test;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
    public async Task StoreTelemetryBatch_WriteFailure_StopsAndPreservesPriorRequestOutcome(
        bool firstWriteSucceeded, string errorCode, bool fromQueue)
    {
        const string describe = """
            {"type":"meta","columns":["column_name","column_type","data_type"]}
            ["temperature","field","FLOAT"]
            ["humidity","field","INT"]
            {"type":"end","rowCount":2,"recordsAffected":-1}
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

    /// <summary>验证 StoreTelemetryBatchAsync_WithSameIngestionKey_DoesNotDuplicateThePoint 对应的测试场景。</summary>
    [Fact]
    public async Task StoreTelemetryBatchAsync_WithSameIngestionKey_DoesNotDuplicateThePoint()
    {
        var deviceId = Guid.NewGuid();
        var storage = CreateStorage("TelemetryData");
        var timestamp = new DateTime(2026, 6, 12, 2, 0, 0, DateTimeKind.Utc);
        var first = CreatePayload(deviceId, timestamp, new Dictionary<string, object>
        {
            ["temperature"] = 20.5
        });
        first.IngestionKey = "sonnetmq:telemetry:test:100";
        var retry = CreatePayload(deviceId, timestamp, new Dictionary<string, object>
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
