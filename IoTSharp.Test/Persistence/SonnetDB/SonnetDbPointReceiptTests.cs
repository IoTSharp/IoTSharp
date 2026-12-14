#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class SonnetDbPointReceiptTests
{
    private static readonly Guid BatchId = Guid.Parse("65a6d105-c1bc-4327-88d8-caaca1dd3252");
    private static readonly SonnetDbPointReceiptSource First = new(Guid.NewGuid(), Guid.NewGuid(), "mq:42", 36);
    private static readonly SonnetDbPointReceiptSource Second = new(First.TenantId, Guid.NewGuid(), "mq:99", 45);
    private const string Point = """{"t":1796817587814,"tags":{},"fields":{"state":"正常"}}""";
    private const string Ok = """{"index":0,"status":"confirmed"}""";
    private const string Bad = """{"index":1,"status":"failed","errorCode":"invalid_point"}""";
    private static byte[] Body(string points) => Encoding.UTF8.GetBytes("{ \"precision\":\"ms\",\"points\":[" + points + "]}\n");

    private static SonnetDbPointReceiptBatch Pair() =>
        SonnetDbPointReceiptBatch.Prepare("telemetry", "sensor", BatchId, [First, Second], Body(Point + "," + Point));

    private static byte[] Reply(SonnetDbPointReceiptBatch batch, string items, Guid? id = null, string? hash = null)
        => Encoding.UTF8.GetBytes($$"""
            {"batchId":"{{id ?? batch.BatchId}}","payloadSha256":"{{hash ?? batch.PayloadSha256}}","items":[{{items}}]}
            """);

    [Fact]
    public void Prepare_UsesExactBytesAndSnapshotsSources()
    {
        var bytes = Body(Point);
        var sources = new[] { First };
        var batch = SonnetDbPointReceiptBatch.Prepare("业务", "sensor 1", BatchId, sources, bytes);
        bytes[0] = 0;
        sources[0] = Second;
        Assert.Equal(Body(Point), batch.Payload.ToArray());
        Assert.Equal(First, Assert.Single(batch.Sources));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Body(Point))).ToLowerInvariant(), batch.PayloadSha256);
        Assert.Equal($"/v1/db/%E4%B8%9A%E5%8A%A1/measurements/sensor%201/json/receipts/{BatchId:D}", batch.Path);
    }

    [Fact]
    public void Reconcile_ReordersByIndexWithoutMergingEqualTimestamps()
    {
        var batch = Pair();
        var result = batch.Reconcile(HttpStatusCode.OK, Reply(batch, Bad + "," + Ok));
        Assert.Equal(SonnetDbPointReceiptAction.Complete, result.Action);
        Assert.Equal(First, result.Items[0].Source);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, result.Items[0].Status);
        Assert.Equal(Second, result.Items[1].Source);
        Assert.Equal(SonnetDbPointReceiptStatus.Failed, result.Items[1].Status);
        Assert.Equal("invalid_point", result.Items[1].ErrorCode);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unexpected")]
    public void Reconcile_UnknownItemDoesNotInvalidateConfirmedIdentity(string status)
    {
        var batch = Pair();
        var result = batch.Reconcile(HttpStatusCode.OK, Reply(batch, Ok + ",{\"index\":1,\"status\":\"" + status + "\"}"));
        Assert.Equal(SonnetDbPointReceiptAction.Query, result.Action);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, result.Items[0].Status);
        Assert.Equal(SonnetDbPointReceiptStatus.Unknown, result.Items[1].Status);
    }

    [Theory]
    [InlineData(Ok)]
    [InlineData(Ok + "," + Ok)]
    [InlineData(Ok + "," + Bad + "," + Bad)]
    [InlineData(Ok + """,{"index":2,"status":"confirmed"}""")]
    [InlineData(Ok + """,{"index":-1,"status":"confirmed"}""")]
    [InlineData(Ok + """,{"index":0,"index":1,"status":"confirmed"}""")]
    [InlineData(Ok + """,{"index":1,"status":"\uD800"}""")]
    public void Reconcile_MalformedIndicesDoNotConfirmAnyPoint(string items)
    {
        var batch = Pair();
        var result = batch.Reconcile(HttpStatusCode.OK, Reply(batch, items));
        Assert.Equal(SonnetDbPointReceiptAction.Query, result.Action);
        Assert.All(result.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Unknown, item.Status));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK)]
    public void Reconcile_LostOrIncompleteResponseOnlyQueriesOriginalBatch(HttpStatusCode? status)
    {
        var batch = Pair();
        var missing = batch.Reconcile(status, "{"u8.ToArray());
        Assert.Equal(SonnetDbPointReceiptAction.Query, missing.Action);
        Assert.All(missing.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Unknown, item.Status));
        var queried = batch.Reconcile(HttpStatusCode.OK, Reply(batch, Ok + "," + Bad));
        Assert.Equal(SonnetDbPointReceiptAction.Complete, queried.Action);
    }

    [Fact]
    public async Task LostPostResponse_OnlyGetsOriginalBatchAndNeverReposts()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var batch = Pair();
        var calls = 0;
        using var client = new HttpClient(new ReceiptHandler(async (request, token) =>
        {
            Assert.Equal(batch.Path, request.RequestUri!.AbsolutePath);
            if (++calls == 1)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("backfill", Assert.Single(request.Headers.GetValues("X-SonnetDB-Workload")));
                Assert.Equal(batch.Payload.ToArray(), await request.Content!.ReadAsByteArrayAsync(token));
                throw new HttpRequestException("response lost");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.False(request.Headers.Contains("X-SonnetDB-Workload"));
            return calls == 2 ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Reply(batch, Bad + "," + Ok)) };
        })) { BaseAddress = new Uri("http://localhost/") };
        var result = await batch.SubmitOnceAsync(client, true, timeout.Token);
        Assert.Equal(2, calls);
        Assert.Equal(SonnetDbPointReceiptAction.Query, result.Action);
        Assert.All(result.Items, x => Assert.Equal(SonnetDbPointReceiptStatus.Unknown, x.Status));
        Assert.Equal(SonnetDbPointReceiptAction.Complete, (await batch.QueryAsync(client, timeout.Token)).Action);
        Assert.Equal(3, calls);
    }

    private sealed class ReceiptHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    [Fact]
    public void Reconcile_IdReuseOrPayloadMismatchRequiresInvestigation()
    {
        var batch = Pair();
        var items = Ok + "," + Bad;
        Assert.Equal(SonnetDbPointReceiptAction.Conflict, batch.Reconcile(HttpStatusCode.Conflict, default).Action);
        Assert.Equal(SonnetDbPointReceiptAction.Conflict, batch.Reconcile(HttpStatusCode.OK, Reply(batch, items, Guid.NewGuid())).Action);
        Assert.Equal(SonnetDbPointReceiptAction.Conflict, batch.Reconcile(HttpStatusCode.OK, Reply(batch, items, hash: new string('0', 64))).Action);
    }

    [Fact]
    public void Prepare_BoundsRequestAndPreventsAmbiguousAttribution()
    {
        var points = Body(string.Join(",", Enumerable.Repeat(Point, 512)));
        var sources = Enumerable.Range(0, 512).Select(i => First with { OriginalIndex = i }).ToArray();
        Assert.Equal(512, SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, sources, points).Sources.Count);
        var bytes = Body(Point);
        var exact = new byte[SonnetDbPointReceiptBatch.MaxPayloadBytes];
        Array.Fill(exact, (byte)' ');
        bytes.CopyTo(exact, 0);
        Assert.Equal(exact.Length, SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First], exact).Payload.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First], new byte[exact.Length + 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [], Body("")));
        Assert.Throws<ArgumentOutOfRangeException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [.. sources, Second], points));
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", Guid.Empty, [First], bytes));
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First, First], Pair().Payload));
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First, Second with { TenantId = Guid.NewGuid() }], Pair().Payload));
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First], points));
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First], Body(Point.Replace("1796817587814", "1.25"))));
        Assert.ThrowsAny<JsonException>(() => SonnetDbPointReceiptBatch.Prepare("db", "sensor", BatchId, [First], "{"u8.ToArray()));
    }
}
