#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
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
    /// <summary>真实嵌入式 SonnetMQ，模拟原生收件箱 HTTP 入口和逐点回执。只推进连续完成前缀，不隔离或转发未决消息。</summary>
    [Theory]
    [InlineData("confirmed", 3, 3)]
    [InlineData("sparse-metrics", 3, 3)]
    [InlineData("marker-prefix", 3, 1)]
    [InlineData("all-markers", 3, 0)]
    [InlineData("skip-rejected", 0, 0)]
    [InlineData("field-rejected", 1, 1)]
    [InlineData("invalid-json", 1, 1)]
    [InlineData("rule-failed", 0, 1)]
    [InlineData("pending-recovery", 0, 0)]
    [InlineData("wrong-start", 0, 0)]
    public async Task SonnetMQ_ServerInbox_AdvancesOnlyCompletedPrefix(string scenario, long expectedNext, int ruleCalls)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        const string group = "iotsharp";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var tenant = Guid.NewGuid();
        var handler = new ReceiptHandler { RejectValue = "reject" };
        var skipped = new ConcurrentQueue<long>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        SndbMqClient? broker = null;
        api.MapPost("/v1/db/events/mq/" + topic + "/inbox", async (JsonElement command, CancellationToken ct) =>
        {
            Assert.Equal(group, command.GetProperty("consumerGroup").GetString());
            var action = command.GetProperty("action").GetString();
            if (action == "decide")
            {
                foreach (var decision in command.GetProperty("decisions").EnumerateArray())
                {
                    if (decision.GetProperty("status").GetString() != "skipped")
                        continue;
                    if (scenario == "skip-rejected")
                        return Results.Conflict();
                    skipped.Enqueue(decision.GetProperty("offset").GetInt64());
                }
            }
            long nextOffset = action == "ack"
                ? await broker!.AckAsync(topic, group, command.GetProperty("offset").GetInt64(), ct)
                : scenario == "wrong-start" ? 1 : 0;
            return Results.Json(new { nextOffset, acquired = true, receiptDatabase = "telemetry", batches = Array.Empty<object>() });
        });
        await api.StartAsync(token);
        using var writer = SonnetDbReceiptWriter.CreateWithInbox(
            new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") },
            "telemetry", id => $"TelemetryData_{id:N}",
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)),
            $"Data Source=sonnetdb+{api.Urls.Single()}/events;Token=testing;Protocol=rest");
        Assert.True(writer.UsesServerInbox);
        var storage = new RecordingTelemetryStorage();
        var effects = new ConcurrentQueue<Guid>();
        await using var provider = CreateConsumer(storage, 0, options => options.RunRules = (device, input, kind) =>
        {
            if (kind == EventType.Telemetry)
            {
                if (scenario == "sparse-metrics")
                {
                    var values = Assert.IsAssignableFrom<IDictionary<string, object>>(input);
                    Assert.DoesNotContain("mem_Total", values.Keys);
                    Assert.DoesNotContain("mem_UsedRate", values.Keys);
                    Assert.DoesNotContain("empty", values.Keys);
                }
                effects.Enqueue(device);
                if (scenario == "rule-failed")
                    throw new InvalidOperationException("Rule outcome unknown.");
            }
            return Task.CompletedTask;
        }, services => services.AddSingleton(writer));

        var client = broker = provider.GetRequiredService<SndbMqClient>();
        var devices = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        if (scenario == "sparse-metrics")
            devices[1] = devices[0];
        int markers = scenario switch { "marker-prefix" => 2, "all-markers" or "skip-rejected" => 3, _ => 0 };
        if (markers != 0)
            devices[1] = devices[2] = devices[0];
        for (int i = 0; i < devices.Length; i++)
        {
            var message = ReceiptMessage(devices[i], i.ToString(), i == 1 && scenario == "field-rejected" ? "reject" : i);
            if (i < markers)
                message.MsgBody = new() { ["QRPayDevice_Message"] = i == 0 ? "" : null! };
            if (scenario == "sparse-metrics")
            {
                message.MsgBody["tmp_value"] = i == 1 ? "offline" : 23;
                message.MsgBody["mem_Total"] = null!;
                message.MsgBody["mem_UsedRate"] = null!;
                message.MsgBody["empty"] = "  ";
            }
            var payload = i == 1 && scenario == "invalid-json" ? "{"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(message);
            await client.PublishAsync(topic, payload, new Dictionary<string, string>(), token);
            if (i == 0 && scenario == "pending-recovery")
                await client.PublishAsync(topic + ".recovery", payload, new Dictionary<string, string>
                {
                    ["x-original-topic"] = topic,
                    ["x-original-offset"] = "0"
                }, token);
        }
        Assert.Equal(0, await client.EnsureConsumerGroupAsync(topic, group, token));
        var health = provider.GetRequiredService<HealthCheckService>();
        if (scenario is "confirmed" or "sparse-metrics" or "marker-prefix" or "all-markers")
        {
            await ConsumeAsync(provider, topic, expectedNext, token);
            Assert.Equal(HealthStatus.Healthy, (await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token)).Status);
        }
        else
        {
            var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
            await worker.StartAsync(token);
            try
            {
                await AssertMainSubscriptionHaltedAsync(health, token);
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await worker.StopAsync(stop.Token);
            }
        }

        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await api.StopAsync(shutdown.Token);
        Assert.Equal(expectedNext, (await client.GetStatsAsync(topic, token)).ConsumerOffsets[group]);
        Assert.Equal(devices.Take(ruleCalls), effects);
        if (markers > 0)
        {
            Assert.Equal(Enumerable.Range(0, scenario == "skip-rejected" ? 0 : markers).Select(i => (long)i), skipped);
            using var request = JsonDocument.Parse(Assert.Single(handler.Posts).Payload);
            var points = request.RootElement.GetProperty("points");
            for (int i = 0; i < markers; i++)
            {
                var field = Assert.Single(points[i].GetProperty("fields").EnumerateObject());
                Assert.Equal("__iotsharp_ingestion_key", field.Name);
                Assert.Equal($"sonnetmq:telemetry:{topic}:{i}", field.Value.GetString());
            }
        }
        Assert.Equal(0, storage.BatchWrites + storage.IndividualWrites);
        Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", token)).NextOffset);
        Assert.Equal(0, (await client.GetStatsAsync(topic + ".errors", token)).NextOffset);
        var recovery = await client.GetStatsAsync(topic + ".recovery", token);
        Assert.Equal(scenario == "pending-recovery" ? 1 : 0, recovery.NextOffset);
        Assert.Equal(0, recovery.ConsumerOffsets.GetValueOrDefault(group));
        if (scenario is "pending-recovery" or "wrong-start")
            Assert.Empty(handler.Posts);
        else
            Assert.Equal(scenario == "invalid-json" ? 1 : 3, Assert.Single(handler.Posts).PointCount);
        if (scenario == "sparse-metrics")
        {
            using var posted = JsonDocument.Parse(Assert.Single(handler.Posts).Payload);
            var fields = posted.RootElement.GetProperty("points")[1].GetProperty("fields");
            Assert.Equal("offline", fields.GetProperty("tmp_value_string").GetString());
            Assert.Equal(1, fields.GetProperty("value").GetDouble());
            Assert.Equal($"sonnetmq:telemetry:{topic}:1", fields.GetProperty("__iotsharp_ingestion_key").GetString());
            Assert.Equal(3, fields.EnumerateObject().Count());
        }
    }
}
