#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class SonnetDbReceiptJournalTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("iotsharp-journal-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private string FilePath => Path.Combine(_directory.FullName, "receipts.sqlite");
    private static readonly SonnetDbPointReceiptSource First = new(Guid.NewGuid(), Guid.NewGuid(), "topic:42", 0);
    private static readonly SonnetDbPointReceiptSource Second = First with { MessageId = "topic:43" };
    private const string PointA = """{"t":123,"tags":{},"fields":{"state":"正常"}}""";
    private const string PointB = """{"t":127,"tags":{},"fields":{"state":75}}""";

    private static SonnetDbPointReceiptBatch Batch(SonnetDbPointReceiptSource[] sources, string points,
        string database = "db", string measurement = "m", Guid? id = null) =>
        SonnetDbPointReceiptBatch.Prepare(database, measurement, id ?? Guid.NewGuid(), sources,
            Encoding.UTF8.GetBytes("{ \"precision\":\"ms\",\"points\":[" + points + "]}\n"));

    private Task<SonnetDbPointReceiptResult> Write(HttpClient client, SonnetDbPointReceiptBatch batch,
        string database = "db", string measurement = "m", bool backfill = false) =>
        new SonnetDbReceiptJournal(FilePath).WriteAsync(client, database, measurement, batch, backfill, _timeout.Token);

    private static HttpResponseMessage Receipt(SonnetDbPointReceiptBatch batch, params string[] states)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
            {
                batchId = batch.BatchId,
                payloadSha256 = batch.PayloadSha256,
                items = states.Select((status, index) => new { index, status, errorCode = status == "failed" ? "invalid_point" : null })
            }))
        };

    [Fact]
    public async Task Reopen_AfterCancellation_OnlyQueriesOriginalPersistedBytesAndIdentity()
    {
        var original = Batch([First], PointA);
        int calls = 0;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(original.Path, request.RequestUri!.AbsolutePath);
            if (++calls == 1)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("backfill", Assert.Single(request.Headers.GetValues("X-SonnetDB-Workload")));
                var raw = await request.Content!.ReadAsByteArrayAsync(token);
                Assert.Equal(original.Payload.ToArray(), raw);
                using var db = SonnetDbJournalConnection.Open(FilePath);
                using var command = db.CreateCommand();
                command.CommandText = "SELECT Payload FROM ReceiptBatch WHERE BatchId=$id";
                command.Parameters.AddWithValue("$id", original.BatchId.ToString("D"));
                Assert.Equal(raw, (byte[])command.ExecuteScalar()!);
                abort.Cancel();
                token.ThrowIfCancellationRequested();
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            return calls == 2 ? new(HttpStatusCode.NotFound) : Receipt(original, "confirmed");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SonnetDbReceiptJournal(FilePath).WriteAsync(client, "db", "m", original, true, abort.Token));
        Assert.Equal(SonnetDbPointReceiptAction.Query, (await Write(client, Batch([First], PointA), backfill: true)).Action);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, (await Write(client, Batch([First], PointA), backfill: true)).Items[0].Status);
        Assert.Equal(SonnetDbPointReceiptAction.Complete, (await Write(client, original, backfill: true)).Action);
        Assert.Equal(3, calls);
    }

    /// <summary>首次补查和重启补查共用内部期限。超时保留已确认前缀，外部取消直传，最终只 GET 原批。</summary>
    [Fact]
    public async Task QueryDeadline_RetainsConfirmedPrefixAndNeverReposts()
    {
        var original = Batch([First, Second], PointA + "," + PointB);
        int posts = 0, gets = 0;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_timeout.Token);
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(original.Path, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal(1, ++posts);
                return Receipt(original, "confirmed", "unknown");
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            var attempt = ++gets;
            if (attempt == 3)
                cancel.Cancel();
            if (attempt <= 3)
                await Task.Delay(TimeSpan.FromSeconds(5), token);
            return Receipt(original, "unknown", "confirmed");
        });
        async Task<SonnetDbPointReceiptResult> Deliver(CancellationToken token)
            => await new SonnetDbReceiptJournal(FilePath, operationTimeout: TimeSpan.FromSeconds(1))
                .WriteAsync(client, "db", "m", original, false, token);

        var initial = await Deliver(_timeout.Token);
        Assert.Equal(SonnetDbPointReceiptAction.Query, initial.Action);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, initial.Items[0].Status);
        Assert.Equal(SonnetDbPointReceiptStatus.Unknown, initial.Items[1].Status);
        Assert.Equal(initial.Items, (await Deliver(_timeout.Token)).Items);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Deliver(cancel.Token));
        var resolved = await Deliver(_timeout.Token);
        Assert.Equal(SonnetDbPointReceiptAction.Complete, resolved.Action);
        Assert.All(resolved.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, item.Status));
        Assert.Equal(1, posts);
        Assert.Equal(4, gets);
    }

    [Fact]
    public async Task Rebatch_OnlyPostsNewPoints_AndPreservesKnownResultsInInputOrder()
    {
        var original = Batch([First, Second], PointA + "," + PointB);
        var third = First with { MessageId = "topic:44" };
        var mixed = Batch([Second, third, First], PointB + "," + PointA + "," + PointA);
        int posts = 0, gets = 0;
        using var client = Client(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(original.Path, request.RequestUri!.AbsolutePath);
                return ++gets == 1 ? new(HttpStatusCode.NotFound) : Receipt(original, "unknown", "failed");
            }
            if (++posts == 1)
                return Receipt(original, "confirmed", "unknown");
            var payload = await request.Content!.ReadAsByteArrayAsync(token);
            using var body = JsonDocument.Parse(payload);
            var point = Assert.Single(body.RootElement.GetProperty("points").EnumerateArray());
            Assert.Equal(PointA, point.GetRawText());
            var id = Guid.Parse(request.RequestUri!.Segments[^1]);
            var fresh = SonnetDbPointReceiptBatch.Prepare("db", "m", id, [third], payload);
            return Receipt(fresh, "confirmed");
        });
        var partial = await Write(client, original);
        Assert.Equal(SonnetDbPointReceiptAction.Query, partial.Action);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, partial.Items[0].Status);
        Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, (await Write(client, Batch([First], PointA))).Items[0].Status);
        Assert.Equal(1, gets);
        var result = await Write(client, mixed);
        Assert.Equal(SonnetDbPointReceiptAction.Complete, result.Action);
        Assert.Equal(mixed.Sources, result.Items.Select(s => s.Source));
        Assert.Equal(SonnetDbPointReceiptStatus.Failed, result.Items[0].Status);
        Assert.Equal("invalid_point", result.Items[0].ErrorCode);
        Assert.All(result.Items.Skip(1), item => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, item.Status));
        Assert.Equal(result.Items, (await Write(client, mixed)).Items);
        Assert.Equal(2, posts);
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task SameMessage_DifferentIdentityOrTargetAndReusedUuid_BlockWithoutSending()
    {
        int requests = 0;
        var initial = Batch([First], PointA);
        Task<HttpResponseMessage> Send(HttpRequestMessage _, CancellationToken token)
        {
            requests++;
            return Task.FromResult(Receipt(initial, "confirmed"));
        }
        using var client = Client(Send);
        using var changed = Client(Send, "https://second.example/");
        Assert.Equal(SonnetDbPointReceiptAction.Complete, (await Write(client, initial)).Action);
        const SonnetDbPointReceiptAction conflict = SonnetDbPointReceiptAction.Conflict;
        Assert.Equal(conflict, (await Write(changed, Batch([First], PointA))).Action);
        Assert.Equal(conflict, (await Write(client, Batch([First], PointA, "other"), "other")).Action);
        Assert.Equal(conflict, (await Write(client, Batch([First], PointA, "db", "other"), "db", "other")).Action);
        Assert.Equal(conflict, (await Write(client, Batch([First with { TenantId = Guid.NewGuid() }], PointA))).Action);
        Assert.Equal(conflict, (await Write(client, Batch([First with { DeviceId = Guid.NewGuid() }], PointA))).Action);
        Assert.Equal(conflict, (await Write(client, Batch([First, Second], PointB + "," + PointA))).Action);
        Assert.Equal(conflict, (await Write(client, Batch([Second], PointB, id: initial.BatchId))).Action);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task ConcurrentDuplicate_CannotSubmitTwice_OrEraseCommittedResultWithStaleGet()
    {
        var first = Batch([First], PointA);
        var post = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var get = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int submissions = 0;
        using var client = Client(async (request, token) =>
        {
            Assert.Equal(first.Path, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref submissions);
                await post.Task.WaitAsync(token);
                return Receipt(first, "confirmed");
            }
            await get.Task.WaitAsync(token);
            return new(HttpStatusCode.NotFound);
        });
        var writer = Write(client, first);
        var reader = Write(client, Batch([First], PointA));
        post.SetResult();
        Assert.Equal(SonnetDbPointReceiptAction.Complete, (await writer).Action);
        get.SetResult();
        Assert.Equal(SonnetDbPointReceiptAction.Complete, (await reader).Action);
        Assert.Equal(1, submissions);
    }

    [Theory]
    [InlineData("UPDATE ReceiptBatch SET Payload = zeroblob(20)")]
    [InlineData("UPDATE ReceiptBatch SET Entry = zeroblob(20)")]
    public async Task CorruptJournal_DoesNotResumeOrResubmit(string damage)
    {
        int calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        await Write(client, Batch([First], PointA));
        using (var connection = SonnetDbJournalConnection.Open(FilePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = damage;
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => Write(client, Batch([First], PointA)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ContradictoryReceipt_PersistsConflictAcrossReopen()
    {
        var batch = Batch([First, Second], PointA + "," + PointB);
        int calls = 0;
        using var client = Client((_, _) => Task.FromResult(++calls switch
        {
            1 => Receipt(batch, "confirmed", "unknown"),
            2 => new HttpResponseMessage(HttpStatusCode.NotFound),
            _ => Receipt(batch, "failed", "confirmed")
        }));
        Assert.Equal(SonnetDbPointReceiptAction.Query, (await Write(client, batch)).Action);
        Assert.Equal(SonnetDbPointReceiptAction.Conflict, (await Write(client, batch)).Action);
        Assert.Equal(SonnetDbPointReceiptAction.Conflict, (await Write(client, Batch([First], PointA))).Action);
        Assert.Equal(3, calls);
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
        string address = "https://database.example/") => new(new Handler(send)) { BaseAddress = new(address) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        foreach (var suffix in new[] { "", "-shm", "-wal", "-journal" })
        {
            var file = Path.GetFullPath(FilePath + suffix);
            if (Path.GetDirectoryName(file) == _directory.FullName)
                File.Delete(file);
        }
        _directory.Delete();
    }
}
