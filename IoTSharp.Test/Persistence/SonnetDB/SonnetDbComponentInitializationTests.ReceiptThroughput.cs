#nullable enable
using System;
using System.Collections.Concurrent;
using System.Data.Common;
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
