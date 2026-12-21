#nullable enable
using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Data;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed partial class SonnetDbComponentInitializationTests
{
    /// <summary>连续满批通过真实本地账本，远程租户与逐点响应使用内存替身。额外轮数只用于单独运行的性能对照。</summary>
    [Fact]
    public async Task MultiReceipt_ConsecutiveBatchesLeaveOnlyVerifiedProofs()
    {
        const int size = 640;
        const long start = 2_000_000_000;
        var batches = int.TryParse(Environment.GetEnvironmentVariable("IOTSHARP_RECEIPT_BENCH_BATCHES"), out int n)
            ? Math.Clamp(n, 1, 96) : 1;
        int warmup = batches > 1 ? 8 : 1;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var tenant = Guid.NewGuid();
        var devices = Enumerable.Range(0, 124).Select(_ => Guid.NewGuid()).ToArray();
        var path = Path.Combine(_root, "consecutive.db");
        var handler = new ReceiptHandler();
        using var writer = new SonnetDbReceiptWriter(
            new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") },
            "telemetry", id => $"TelemetryData_{id:N}", path,
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)),
            1, 1, multiMeasurement: true, compactAcknowledged: true);
        var stages = new ConcurrentDictionary<string, double>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name.StartsWith("telemetry.receipt.", StringComparison.Ordinal))
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((metric, elapsed, _, _) =>
            stages.AddOrUpdate(metric.Name, elapsed, (_, sum) => sum + elapsed));
        listener.Start();
        var elapsedMs = new double[batches];
        for (int batch = 0; batch < warmup + batches; batch++)
        {
            token.ThrowIfCancellationRequested();
            var first = start + batch * size;
            var messages = Enumerable.Range(0, size).Select(i => ReceiptMessage(
                devices[i % devices.Length], (first + i).ToString(CultureInfo.InvariantCulture), i)).ToArray();
            if (batch == warmup)
                stages.Clear();
            long begin = Stopwatch.GetTimestamp();
            var window = await writer.WriteAsync(messages, true, token);
            Assert.Equal(size, window.Confirmed);
            writer.RecordNoRules(window, messages, token);
            writer.AcknowledgeThrough("iotsharp.services.datastream.telemetrydata", first + size - 1, token);
            if (batch >= warmup)
                elapsedMs[batch - warmup] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        }
        Assert.Equal(warmup + batches, handler.Posts.Count);
        Assert.Empty(handler.Gets);
        using var connection = SonnetDbJournalConnection.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT AckThrough, (SELECT count(*) FROM ReceiptProof WHERE AckThrough=LastOffset AND PointCount=640),
                   (SELECT count(*) FROM ReceiptBatch), (SELECT count(*) FROM ReceiptSource), (SELECT count(*) FROM RuleExecution)
            FROM ReceiptRetention
            """;
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(start + (warmup + batches) * size - 1, row.GetInt64(0));
        Assert.Equal(warmup + batches, row.GetInt32(1));
        Assert.Equal(0, row.GetInt32(2));
        Assert.Equal(0, row.GetInt32(3));
        Assert.Equal(0, row.GetInt32(4));
        Array.Sort(elapsedMs);
        _output.WriteLine($"batches={batches} mean_ms={elapsedMs.Average():F3} p95_ms={elapsedMs[(int)Math.Ceiling(batches * 0.95) - 1]:F3}");
        foreach (var (stage, sum) in stages.OrderBy(pair => pair.Key))
            _output.WriteLine($"{stage} mean_ms={sum / batches:F3}");
    }

    /// <summary>只读核验从短暂过载中恢复后才登记一次，非准入错误和持续过载不发送请求。</summary>
    [Theory]
    [InlineData("sql_overloaded", 1, 2)]
    [InlineData("sql_admission_timeout", 2, 3)]
    [InlineData("sql_overloaded", 6, 6)]
    [InlineData("sql_invalid", 1, 1)]
    public async Task MultiReceipt_RetriesOnlyTransientTenantReads(string error, int failures, int attempts)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var tenant = Guid.NewGuid();
        int reads = 0;
        var receipts = new ReceiptHandler();
        using var writer = new SonnetDbReceiptWriter(
            new HttpClient(receipts) { BaseAddress = new Uri("http://receipts.test/") },
            "telemetry", _ => "sensor", Path.Combine(_root, "overload.db"),
            (ids, _) => ++reads <= failures
                ? throw new SndbServerException(error, "admission", HttpStatusCode.ServiceUnavailable)
                : Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)),
            1, 1, multiMeasurement: true);
        var messages = new[] { ReceiptMessage(Guid.NewGuid(), "10", 1) };
        if (attempts > failures)
        {
            Assert.Equal(1, (await writer.WriteAsync(messages, true, timeout.Token)).Confirmed);
            Assert.Single(receipts.Posts);
        }
        else
        {
            await Assert.ThrowsAsync<SndbServerException>(() => writer.WriteAsync(messages, true, timeout.Token));
            Assert.Empty(receipts.Posts);
        }
        Assert.Equal(attempts, reads);
        Assert.Empty(receipts.Gets);
    }

    /// <summary>满批登记、重投和压缩均按原始身份处理。每次交付重新核验归属，不复用前批租户。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(640)]
    public async Task MultiReceipt_FreshBatchAndReplay_ValidateOwnersAndPreserveProof(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var stages = new ConcurrentDictionary<string, int>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing"
                && instrument.Name.StartsWith("telemetry.receipt.", StringComparison.Ordinal))
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
            stages.AddOrUpdate(instrument.Name, 1, static (_, seen) => seen + 1));
        listener.Start();
        var sizes = new ConcurrentQueue<int>();
        var tenant = Guid.NewGuid();
        var current = tenant;
        var handler = new ReceiptHandler();
        using var writer = new SonnetDbReceiptWriter(
            new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") },
            "telemetry", device => $"TelemetryData_{device:N}", Path.Combine(_root, "throughput.db"),
            (ids, _) =>
            {
                sizes.Enqueue(ids.Length);
                return Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)current));
            }, 1, 1, multiMeasurement: true, compactAcknowledged: true);
        var devices = Enumerable.Range(0, Math.Min(count, 320)).Select(_ => Guid.NewGuid()).ToArray();
        var messages = Enumerable.Range(0, count).Select(i =>
            ReceiptMessage(devices[i % devices.Length], (1000 + i).ToString(CultureInfo.InvariantCulture), i)).ToArray();

        var window = await writer.WriteAsync(messages, true, token);
        Assert.Equal(count, window.Confirmed);
        writer.RecordNoRules(window, messages, token);
        Assert.Equal(count, (await writer.WriteAsync(messages, true, token)).Confirmed);
        writer.RecordNoRules(window, messages, token);
        current = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync(messages, true, token));
        current = tenant;
        writer.AcknowledgeThrough("iotsharp.services.datastream.telemetrydata", 999 + count, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync(messages, true, token));
        Assert.Equal(Enumerable.Repeat(devices.Length, 4), sizes);
        Assert.Equal(count, Assert.Single(handler.Posts).PointCount);
        Assert.Empty(handler.Gets);
        Assert.All(new[] { "tenant", "encode", "register", "post", "record", "no_rules", "compact" },
            stage => Assert.Contains("telemetry.receipt." + stage, stages.Keys));
    }

    /// <summary>使用真实平台模型检查满批只读一页，下一批能观察到末台设备已删除。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(640)]
    public async Task MultiReceipt_ResolvesActiveDevicesInOneQueryPerDelivery(int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
        var commands = new TenantReadCounter();
        collection.AddDbContext<ApplicationDbContext>(o =>
            o.UseSonnetDB($"Data Source={Path.Combine(_root, "db")}").AddInterceptors(commands));
        await using var provider = collection.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(token);
        var tenant = new Tenant { Id = Guid.NewGuid(), Name = "receipt-owner" };
        db.Tenant.Add(tenant);
        var devices = Enumerable.Range(0, count).Select(i =>
            new Device { Id = Guid.NewGuid(), TenantId = tenant.Id, Name = $"receipt-{i}" }).ToArray();
        db.Device.AddRange(devices);
        await db.SaveChangesAsync(token);
        var receipts = new ReceiptHandler();
        using var writer = new SonnetDbReceiptWriter(
            new HttpClient(receipts) { BaseAddress = new Uri("http://receipts.test/") },
            "telemetry", device => $"TelemetryData_{device:N}", Path.Combine(_root, "tenant.db"),
            provider.GetRequiredService<IServiceScopeFactory>(), 1, 1, multiMeasurement: true);
        var messages = devices.Select((device, i) =>
            ReceiptMessage(device.Id, (1000 + i).ToString(CultureInfo.InvariantCulture), i)).ToArray();
        commands.Count = 0;
        var window = await writer.WriteAsync(messages, true, token);
        Assert.Equal(count, window.Confirmed);
        Assert.Equal(1, commands.Count);
        Assert.All(devices, d => Assert.Equal(tenant.Id, window.Tenants[d.Id]));

        devices[^1].Deleted = true;
        await db.SaveChangesAsync(token);
        commands.Count = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync(messages, true, token));
        Assert.Equal(1, commands.Count);
        Assert.Single(receipts.Posts);
    }

    private sealed class TenantReadCounter : DbCommandInterceptor
    {
        public int Count { get; set; }

        /// <inheritdoc />
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return new(result);
        }
    }
}
