#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using SonnetDB.Data.Mq;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed partial class SonnetDbComponentInitializationTests
{
    private SonnetDbReceiptWriter MultiWriter(ReceiptHandler handler, Func<Guid, Guid?> tenant,
        Func<Guid, string>? target = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") }, "telemetry",
            target ?? (device => $"TelemetryData_{device:N}"), Path.Combine(_root, "multi.db"),
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, tenant)), 1, 1, multiMeasurement: true);

    [Fact]
    public async Task MultiReceipt_SeparatesTenantsAndRestoresOriginalFailureOffset()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var handler = new ReceiptHandler { RejectValue = "reject" };
        using var writer = MultiWriter(handler, id => id == b ? b : a);
        var messages = new[] { ReceiptMessage(a, "1", 1), ReceiptMessage(b, "2", true),
            ReceiptMessage(c, "3", "reject"), ReceiptMessage(a, "4", 4) };
        var window = await writer.WriteAsync(messages, true, timeout.Token);
        Assert.Equal(2, window.Confirmed);
        Assert.Equal(2, window.Failure!.MessageIndex);
        Assert.Equal(c, window.Failure.DeviceId);
        Assert.Equal(2, handler.Posts.Count);
        var together = Assert.Single(handler.Posts, p => p.PointCount == 3);
        using var payload = JsonDocument.Parse(together.Payload);
        Assert.Equal(new[] { a, c, a }.Select(id => $"TelemetryData_{id:N}"),
            payload.RootElement.GetProperty("points").EnumerateArray().Select(p => p.GetProperty("measurement").GetString()));
        Assert.Equal(1, (await writer.WriteAsync(messages[3..], true, timeout.Token)).Confirmed);
        Assert.Equal(2, handler.Posts.Count);
    }

    [Fact]
    public async Task MultiReceipt_RejectsAmbiguousTargetOrUnknownOwnerBeforeAnyPost()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var handler = new ReceiptHandler();
        var messages = new[] { ReceiptMessage(a, "1", 1), ReceiptMessage(b, "2", true) };
        using var missing = MultiWriter(handler, id => id == a ? a : null);
        using var ambiguous = MultiWriter(handler, _ => a, id => id == a ? "Table" : "table");
        await Assert.ThrowsAsync<InvalidDataException>(() => missing.WriteAsync(messages, true, timeout.Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => ambiguous.WriteAsync(messages, true, timeout.Token));
        Assert.Empty(handler.Posts);
    }

    [Fact]
    public async Task MultiReceipt_RequiresOriginalTimeAndJournalForReplay()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var id = Guid.NewGuid();
        var handler = new ReceiptHandler();
        using var writer = MultiWriter(handler, _ => id);
        var missing = JsonSerializer.Deserialize<PlayloadData>("""{"MsgBody":{"speed":1}}""")!;
        missing.DeviceId = id;
        missing.IngestionKey = "missing";
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync([missing], true, timeout.Token));
        var message = ReceiptMessage(id, "1", 1);
        message.IsRecoveryReplay = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => writer.WriteAsync([message], true, timeout.Token));
        Assert.Empty(handler.Posts);
        message.IsRecoveryReplay = false;
        Assert.Equal(1, (await writer.WriteAsync([message], true, timeout.Token)).Confirmed);
        message.IsRecoveryReplay = true;
        Assert.Equal(1, (await writer.WriteAsync([message], true, timeout.Token)).Confirmed);
        Assert.Single(handler.Posts);
    }

    [Fact]
    public async Task MultiReceipt_UnknownPreventsFreshSuffixAndChangedTableCannotResubmit()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var id = Guid.NewGuid();
        var handler = new ReceiptHandler { UnknownPost = true };
        var messages = new[] { ReceiptMessage(id, "1", 1), ReceiptMessage(id, "2", 2) };
        using var writer = MultiWriter(handler, _ => id);
        Assert.Equal(0, (await writer.WriteAsync(messages[..1], true, timeout.Token)).Confirmed);
        Assert.Equal(0, (await writer.WriteAsync(messages, true, timeout.Token)).Confirmed);
        using var changed = MultiWriter(handler, _ => id, _ => "other");
        await Assert.ThrowsAsync<InvalidDataException>(() => changed.WriteAsync(messages, true, timeout.Token));
        Assert.Single(handler.Posts);
        Assert.Equal(2, handler.Gets.Count);
        handler.UnknownPost = false;
        Assert.Equal(1, (await writer.WriteAsync(messages, true, timeout.Token)).Confirmed);
        Assert.Single(handler.Posts);
        Assert.Equal(1, (await writer.WriteAsync(messages[1..], true, timeout.Token)).Confirmed);
        Assert.Equal(2, handler.Posts.Count);
    }

    /// <summary>真实队列区分未决与明确失败。前者保留原位点，后者只隔离被拒的一条，后缀复用账本。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiReceipt_QueueNeverParksUnresolvedWrites(bool unknown)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        var tenant = Guid.NewGuid();
        var handler = new ReceiptHandler { UnknownPost = unknown, RejectValue = "reject" };
        using var writer = MultiWriter(handler, _ => tenant);
        var storage = new RecordingTelemetryStorage();
        var effects = new ConcurrentQueue<Guid>();
        await using var provider = CreateConsumer(storage, 0, options => options.RunRules = (device, _, kind) =>
        {
            if (kind == EventType.Telemetry) effects.Enqueue(device);
            return Task.CompletedTask;
        }, services => services.AddSingleton(writer));
        var client = provider.GetRequiredService<SndbMqClient>();
        var devices = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (int i = 0; i < devices.Length; i++)
        {
            var message = ReceiptMessage(devices[i], i.ToString(), i == 1 ? "reject" : i);
            await client.PublishAsync(topic, JsonSerializer.SerializeToUtf8Bytes(message), new Dictionary<string, string>(), token);
        }
        if (!unknown)
        {
            await ConsumeAsync(provider, topic, 3, token);
            var dead = Assert.Single(await client.PullAsync(topic + ".dlq", "check", 2, token));
            Assert.Equal("1", dead.Headers["x-original-offset"]);
            Assert.Equal(new[] { devices[0], devices[2] }, effects);
            Assert.Empty(handler.Gets);
        }
        else
        {
            var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
            var health = provider.GetRequiredService<HealthCheckService>();
            await worker.StartAsync(token);
            try
            {
                var report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
                for (int attempt = 0; attempt < 100 && report.Status == HealthStatus.Healthy; attempt++)
                {
                    await Task.Delay(250, token);
                    report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
                }
                Assert.Equal(HealthStatus.Unhealthy, report.Status);
                Assert.Contains("telemetry-data", report.Entries["SonnetMQ subscriptions"].Description);
                Assert.Equal(0, (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
                Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", token)).NextOffset);
                Assert.Equal(5, handler.Gets.Count);
                Assert.Empty(effects);
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await worker.StopAsync(stop.Token);
            }
        }
        Assert.Equal(3, Assert.Single(handler.Posts).PointCount);
        Assert.Equal(0, (await client.GetStatsAsync(topic + ".recovery", token)).NextOffset);
        Assert.Equal(0, storage.BatchWrites + storage.IndividualWrites);
    }
}
