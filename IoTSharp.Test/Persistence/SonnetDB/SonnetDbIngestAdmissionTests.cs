#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>用回环 HTTP 核对联合摄取的准入重试和未知结果边界，不启动消费或访问真实业务数据。</summary>
public sealed class SonnetDbIngestAdmissionTests
{
    /// <summary>明确未登记才重试。若请求已登记，响应丢失或限流只允许按原 UUID 查询。</summary>
    [Theory]
    [InlineData("receipt_busy", true, 2, 0)]
    [InlineData("backfill_rate_limited", true, 2, 0)]
    [InlineData("lost-response", true, 1, 1)]
    [InlineData("registered", true, 1, 1)]
    [InlineData("foreign", false, 1, 0)]
    [InlineData("changed-source", false, 1, 0)]
    [InlineData("changed-payload", false, 1, 0)]
    [InlineData("moved", false, 1, 0)]
    [InlineData("unknown429", false, 1, 0)]
    [InlineData("wrong-status", false, 1, 0)]
    [InlineData("lost-unregistered", false, 1, 0)]
    public async Task NativeIngest_AdmissionRequiresExplicitRejectionAndSafeReadback(
        string mode, bool success, int expectedPosts, int expectedQueries)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        const string topic = SonnetDbConsumerInbox.Topic;
        const string target = "telemetry";
        var source = new SonnetDbPointReceiptSource(Guid.NewGuid(), Guid.NewGuid(), $"sonnetmq:telemetry:{topic}:41", 0);
        var point = new
        {
            measurement = "meter", t = 1234, tags = new { host = "a" },
            fields = new { value = 1.5, __iotsharp_ingestion_key = source.MessageId }
        };
        var batch = SonnetDbPointReceiptBatch.Prepare(target, null, Guid.NewGuid(), [source],
            JsonSerializer.SerializeToUtf8Bytes(new { precision = "ms", points = new[] { point } }));
        var commands = new ConcurrentQueue<string>();
        var submitted = new ConcurrentQueue<JsonElement>();
        var queries = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();

        IResult Receipt() => Results.Json(new
        {
            batchId = batch.BatchId, payloadSha256 = batch.PayloadSha256,
            items = new[] { new { index = 0, status = "confirmed" } }
        });
        server.MapGet(batch.Path, (HttpContext context) =>
        {
            queries.Enqueue(context.Request.Path.ToString());
            return Receipt();
        });
        server.MapPost($"/v1/db/events/mq/{topic}/inbox", (JsonElement command, HttpContext context) =>
        {
            var action = command.GetProperty("action").GetString()!;
            commands.Enqueue(action);
            if (action == "ingest")
            {
                submitted.Enqueue(command.Clone());
                if (submitted.Count > 1)
                    return Receipt();
                if (mode is "lost-response" or "lost-unregistered")
                {
                    context.Abort();
                    return Results.Empty;
                }
                if (mode == "backfill_rate_limited")
                    context.Response.Headers.RetryAfter = "1";
                var error = mode switch
                {
                    "backfill_rate_limited" => "backfill_rate_limited",
                    "unknown429" => "unknown_limit",
                    _ => "receipt_busy"
                };
                return Results.Json(new { error, message = "synthetic admission response" },
                    statusCode: mode == "wrong-status" ? 503 : 429);
            }
            if (action is not ("read" or "result"))
                return Results.Conflict();
            object[] batches = [];
            if (action == "read" && submitted.TryPeek(out var original)
                && mode is "registered" or "lost-response" or "foreign" or "changed-source" or "changed-payload")
            {
                batches = [new
                {
                    batchId = mode == "foreign" ? Guid.NewGuid() : batch.BatchId,
                    payload = mode == "changed-payload" ? "{}"u8.ToArray() : batch.Payload.ToArray(),
                    sources = mode == "changed-source"
                        ? JsonSerializer.SerializeToElement(new[] { new { offset = 41, identity = "different" } })
                        : original.GetProperty("sources"),
                    results = new byte[] { 0 }
                }];
            }
            return Results.Json(new
            {
                nextOffset = mode == "moved" && !submitted.IsEmpty ? 42 : 41,
                receiptDatabase = target, acquired = true, supportsIngest = true,
                hasPendingBatches = batches.Length != 0, batches
            });
        });
        await server.StartAsync(token);
        try
        {
            var endpoint = server.Urls.Single();
            using var client = new HttpClient { BaseAddress = new Uri(endpoint), Timeout = TimeSpan.FromSeconds(4) };
            using var inbox = new SonnetDbConsumerInbox($"Data Source=sonnetdb+{endpoint}/events;Token=testing;Protocol=rest",
                target, enableIngest: true);
            await inbox.ReconcileConsumerAsync(topic, "iotsharp", 41, token);
            Assert.True(inbox.UsesNativeIngest);
            SonnetDbPointReceiptResult? actual = null;
            var failure = await Record.ExceptionAsync(async () =>
            {
                actual = await inbox.WriteAsync(client, target, null, batch, backfill: true, token);
            });
            if (success)
            {
                Assert.Null(failure);
                Assert.NotNull(actual);
                Assert.Equal(SonnetDbPointReceiptAction.Complete, actual.Action);
                Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, Assert.Single(actual.Items).Status);
            }
            else
            {
                Assert.True(failure is InvalidDataException or InvalidOperationException or HttpRequestException,
                    failure?.ToString() ?? "未核实登记状态时必须拒绝提交。");
            }
            Assert.Equal(expectedPosts, submitted.Count);
            Assert.Equal(expectedQueries, queries.Count);
            Assert.Equal(expectedQueries, commands.Count(action => action == "result"));
            Assert.DoesNotContain(commands, action => action is not ("read" or "ingest" or "result"));
            if (expectedPosts == 2)
                Assert.Equal(new[] { "read", "ingest", "read", "ingest" }, commands.ToArray());
            var originalSources = submitted.First().GetProperty("sources").GetRawText();
            Assert.All(submitted, command =>
            {
                Assert.Equal("iotsharp", command.GetProperty("consumerGroup").GetString());
                Assert.Equal(batch.BatchId, command.GetProperty("batchId").GetGuid());
                Assert.Equal(batch.Payload.ToArray(), command.GetProperty("payload").GetBytesFromBase64());
                Assert.Equal(originalSources, command.GetProperty("sources").GetRawText());
            });
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.StopAsync(stop.Token);
        }
    }
}
