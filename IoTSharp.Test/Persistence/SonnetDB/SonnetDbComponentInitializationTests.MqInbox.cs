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
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        SndbMqClient? broker = null;
        api.MapPost("/v1/db/events/mq/" + topic + "/inbox", async (JsonElement command, CancellationToken ct) =>
        {
            Assert.Equal(group, command.GetProperty("consumerGroup").GetString());
            var action = command.GetProperty("action").GetString();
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
        await using var provider = CreateConsumer(storage, 0, options => options.RunRules = (device, _, kind) =>
        {
            if (kind == EventType.Telemetry)
            {
                effects.Enqueue(device);
                if (scenario == "rule-failed")
                    throw new InvalidOperationException("Rule outcome unknown.");
            }
            return Task.CompletedTask;
        }, services => services.AddSingleton(writer));

        var client = broker = provider.GetRequiredService<SndbMqClient>();
        var devices = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        for (int i = 0; i < devices.Length; i++)
        {
            var message = ReceiptMessage(devices[i], i.ToString(), i == 1 && scenario == "field-rejected" ? "reject" : i);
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
        if (scenario == "confirmed")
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
    }
}
