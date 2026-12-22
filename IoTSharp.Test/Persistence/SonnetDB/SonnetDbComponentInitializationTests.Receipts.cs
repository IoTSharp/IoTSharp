#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed partial class SonnetDbComponentInitializationTests
{
    [Fact]
    public async Task SonnetDBReceiptWriter_MixedReply_ConfirmsOnlyTheContiguousPrefix()
    {
        var device = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var handler = new ReceiptHandler { RejectValue = "reject" };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") };
        using var writer = new SonnetDbReceiptWriter(
            client, "telemetry", _ => "TelemetryData", Path.Combine(_root, "receipts.db"),
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)),
            realtimeConcurrency: 1, backfillConcurrency: 1);

        var messages = new[]
        {
            ReceiptMessage(device, "one", 1),
            ReceiptMessage(device, "two", "reject"),
            ReceiptMessage(device, "three", 3)
        };

        var result = await writer.WriteAsync(messages, backfill: false, CancellationToken.None);

        Assert.Equal(1, result.Confirmed);
        Assert.NotNull(result.Failure);
        Assert.Equal(1, result.Failure!.MessageIndex);
        Assert.Equal("point_rejected", result.Failure.Reason);
        Assert.Single(handler.Posts);
        Assert.Equal(3, Assert.Single(handler.Posts).PointCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonnetDBReceiptWriter_UnknownPost_IsQueriedAfterRestartWithoutAnotherPost(bool empty)
    {
        var device = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var handler = new ReceiptHandler { UnknownPost = true };
        var journal = Path.Combine(_root, "restart-receipts.db");
        var messages = new[] { ReceiptMessage(device, "one", 1), ReceiptMessage(device, "two", 2) };
        if (empty)
            messages[0].MsgBody = new() { ["QRPayDevice_Message"] = "" };

        using (var client = new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") })
        using (var writer = NewReceiptWriter(client, journal, tenant))
        {
            var first = await writer.WriteAsync(messages, backfill: false, CancellationToken.None);
            Assert.Equal(0, first.Confirmed);
            Assert.Null(first.Failure);
        }

        handler.UnknownPost = false;
        using (var client = new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") })
        using (var writer = NewReceiptWriter(client, journal, tenant))
        {
            var second = await writer.WriteAsync(messages, backfill: false, CancellationToken.None);
            Assert.Equal(2, second.Confirmed);
            Assert.Null(second.Failure);
        }

        Assert.Single(handler.Posts);
        Assert.True(handler.Gets.Count >= 2);

    }

    private SonnetDbReceiptWriter NewReceiptWriter(HttpClient client, string journal, Guid tenant)
        => new(client, "telemetry", _ => "TelemetryData", journal,
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)),
            realtimeConcurrency: 1, backfillConcurrency: 1);

    private static PlayloadData ReceiptMessage(Guid device, string key, object value)
        => new()
        {
            DeviceId = device,
            IngestionKey = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:" + key,
            ts = DateTime.UnixEpoch.AddMilliseconds(100 + key.Length),
            MsgBody = new Dictionary<string, object> { ["value"] = value }
        };

    private sealed class ReceiptHandler : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<ReceiptRequest> Posts = new();
        internal readonly ConcurrentQueue<Uri> Gets = new();
        internal string? RejectValue { get; init; }
        internal volatile bool UnknownPost;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Method == HttpMethod.Get)
            {
                Gets.Enqueue(request.RequestUri!);
                if (UnknownPost)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(Reply(request.RequestUri!, Posts.LastOrDefault()));
            }

            if (request.Method != HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
            var body = request.Content!.ReadAsByteArrayAsync(cancellationToken).GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(body);
            int count = document.RootElement.GetProperty("points").GetArrayLength();
            var id = Guid.Parse(request.RequestUri!.Segments[^1]);
            var saved = new ReceiptRequest(id, body, count);
            Posts.Enqueue(saved);
            if (UnknownPost)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(Reply(request.RequestUri!, saved));
        }

        private HttpResponseMessage Reply(Uri uri, ReceiptRequest? request)
        {
            if (request is null)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            using var document = JsonDocument.Parse(request.Payload);
            var items = new StringBuilder();
            int index = 0;
            foreach (var point in document.RootElement.GetProperty("points").EnumerateArray())
            {
                if (index != 0)
                    items.Append(',');
                var fields = point.GetProperty("fields");
                bool reject = RejectValue is not null
                    && (fields.TryGetProperty("value_string", out var value) || fields.TryGetProperty("value", out value))
                    && value.ValueKind == JsonValueKind.String && value.GetString() == RejectValue;
                items.Append(reject
                    ? $$"""{"index":{{index}},"status":"failed","errorCode":"point_rejected"}"""
                    : $$"""{"index":{{index}},"status":"confirmed"}""");
                index++;
            }
            string hash = Convert.ToHexString(SHA256.HashData(request.Payload)).ToLowerInvariant();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"batchId":"{{request.BatchId:D}}","payloadSha256":"{{hash}}","items":[{{items}}]}""",
                    Encoding.UTF8, "application/json")
            };
            return response;
        }

        internal sealed record ReceiptRequest(Guid BatchId, byte[] Payload, int PointCount);
    }
}
