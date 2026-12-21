#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>只使用每例独占的本地数据库，模拟消费组确认、回执重查和确认之后的应用重启。</summary>
public sealed class SonnetDbReceiptJournalRetentionTests : IDisposable
{
    private const string Topic = "iotsharp.services.datastream.telemetrydata";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("iotsharp-retention-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(25));
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _device = Guid.NewGuid();
    private string FilePath => Path.Combine(_directory.FullName, "dedicated.db");
    private CancellationToken Token => _timeout.Token;

    private SonnetDbPointReceiptBatch Batch(params long[] offsets) => Create(Guid.NewGuid(),
        offsets.Select(n => $"sonnetmq:telemetry:{Topic}:" + n.ToString(CultureInfo.InvariantCulture)).ToArray());

    private SonnetDbPointReceiptBatch Create(Guid id, params string[] keys)
    {
        var sources = keys.Select(key => new SonnetDbPointReceiptSource(_tenant, _device, key, 0)).ToArray();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            precision = "ms",
            points = keys.Select(key => new
            {
                measurement = "telemetry", t = 123, tags = new { },
                fields = new { value = 1, __iotsharp_ingestion_key = key }
            })
        });
        return SonnetDbPointReceiptBatch.Prepare("db", null, id, sources, payload);
    }

    private sealed class Replies(SonnetDbPointReceiptBatch batch, string lastStatus) : HttpMessageHandler
    {
        internal int Posts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(batch.Path, request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Post)
                Assert.Equal(1, ++Posts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    batchId = batch.BatchId,
                    payloadSha256 = batch.PayloadSha256,
                    items = batch.Sources.Select((_, index) => new
                    {
                        index,
                        status = index == batch.Sources.Count - 1 ? lastStatus : "confirmed",
                        errorCode = index == batch.Sources.Count - 1 && lastStatus == "failed" ? "point_rejected" : null
                    })
                }))
            });
        }
    }

    private async Task Submit(SonnetDbReceiptJournal journal, SonnetDbPointReceiptBatch batch, string last = "confirmed")
    {
        using var replies = new Replies(batch, last);
        using var client = new HttpClient(replies) { BaseAddress = new Uri("http://receipts.test/") };
        await journal.WriteAsync(client, "db", null, batch, true, Token);
        Assert.Equal(1, replies.Posts);
    }

    private void Complete(SonnetDbPointReceiptBatch batch) =>
        new SonnetDbRuleLedger(FilePath).RecordNoRules(
            batch.Sources.Select(s => (s.TenantId, s.DeviceId, s.MessageId, "fingerprint")).ToArray(), Token);

    private long Scalar(string sql)
    {
        Token.ThrowIfCancellationRequested();
        using var connection = SonnetDbJournalConnection.Open(FilePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>跨块、非连续位点及不足一块的尾部仍按原序登记，重开后只复用原证明。</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(17)]
    [InlineData(639)]
    public async Task BlockInsert_ReopenAndReplayPreservesEveryPosition(int count)
    {
        var offsets = Enumerable.Range(0, count).Select(i => 2_000_000_000L + 3 * i).ToArray();
        var batch = Batch(offsets);
        await Submit(new SonnetDbReceiptJournal(FilePath, true), batch);
        var reopened = new SonnetDbReceiptJournal(FilePath, true);
        using var replies = new Replies(batch, "confirmed");
        using var client = new HttpClient(replies) { BaseAddress = new Uri("http://receipts.test/") };
        var result = await reopened.WriteAsync(client, "db", null, Batch(offsets), true, Token);
        Assert.Equal(0, replies.Posts);
        Assert.Equal(batch.Sources, result.Items.Select(i => i.Source));
        Assert.All(result.Items, i => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, i.Status));
        Complete(batch);
        Complete(batch);
        Assert.Equal(count, Scalar("SELECT count(*) FROM RuleExecution"));
        reopened.AcknowledgeThrough(Topic, offsets[^1], Token);
        Assert.Equal(0, Scalar("SELECT count(*) FROM ReceiptSource"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM RuleExecution"));
        Assert.Equal(offsets[^1], Scalar("SELECT AckThrough FROM ReceiptProof"));
    }

    /// <summary>已开始或指纹不符的旧凭证阻止本批其余登记，不能越过冲突行留下新的完成凭证。</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(9, true)]
    [InlineData(16, false)]
    [InlineData(639, true)]
    public async Task BlockInsert_UnresolvedOrConflictingRuleRollsBackAllBlocks(int conflict, bool started)
    {
        var batch = Batch(Enumerable.Range(0, 640).Select(i => (long)i).ToArray());
        await Submit(new SonnetDbReceiptJournal(FilePath, true), batch);
        var ledger = new SonnetDbRuleLedger(FilePath);
        var id = batch.Sources[conflict].MessageId;
        if (started)
            await Assert.ThrowsAsync<IOException>(() => ledger.ExecuteOnceAsync(_tenant, _device, id,
                "fingerprint", () => throw new IOException(), Token));
        else
            ledger.RecordNoRules([(_tenant, _device, id, "old-fingerprint")], Token);

        Assert.Throws<InvalidOperationException>(() => Complete(batch));
        Assert.Equal(1, Scalar("SELECT count(*) FROM RuleExecution"));
        Assert.Equal(started ? 1 : 0, Scalar("SELECT count(*) FROM RuleExecution WHERE Status='started'"));
        Assert.Equal(640, Scalar("SELECT count(*) FROM ReceiptSource"));
        Assert.Equal(-1, Scalar("SELECT AckThrough FROM ReceiptRetention"));
    }

    /// <summary>审批只能核销已确认且本次全批无需规则的原队首。确认、压缩后仍能追溯人工决定。</summary>
    [Fact]
    public async Task ReviewedNoRules_RequiresOriginalProofAndRetainsDecisionAfterAck()
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var batch = Batch(0, 1);
        await Submit(journal, batch);
        var ledger = new SonnetDbRuleLedger(FilePath);
        var fingerprint = new string('A', 64);
        var messages = batch.Sources.Select(s => (s.TenantId, s.DeviceId, s.MessageId, fingerprint)).ToArray();
        await Assert.ThrowsAsync<IOException>(() => ledger.ExecuteOnceAsync(_tenant, _device, messages[0].MessageId,
            fingerprint, () => throw new IOException(), Token));
        long started = Scalar("SELECT StartedAtUnixMs FROM RuleExecution");
        string review = $"{Guid.NewGuid():D}:{batch.BatchId:D}:{batch.PayloadSha256}:{started}:{fingerprint}";
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(messages, Token));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(messages[..1], Token, review));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(messages, Token, review[..^1] + "B"));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(messages, Token,
            review.Replace(batch.PayloadSha256, new string('0', 64))));
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(messages, Token,
            review.Replace(batch.BatchId.ToString("D"), Guid.NewGuid().ToString("D"))));
        Assert.Equal(1, Scalar("SELECT count(*) FROM RuleExecution WHERE Status='started'"));
        ledger.RecordNoRules(messages, Token, review);
        ledger.RecordNoRules(messages, Token, review);
        Assert.Equal(2, Scalar("SELECT count(*) FROM RuleExecution WHERE Status='completed'"));
        Assert.Equal(-1, Scalar("SELECT AckThrough FROM ReceiptRetention"));
        journal.AcknowledgeThrough(Topic, 1, Token);
        Assert.Equal(0, Scalar("SELECT count(*) FROM RuleExecution"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM RuleExecutionReview WHERE Disposition='historical_effect_unknown_current_no_rules'"));
        Assert.Equal(started, Scalar("SELECT StartedAtUnixMs FROM RuleExecutionReview"));
    }

    /// <summary>非连续同租户批次要等末位点确认。压缩后重启、混合新旧重投或换目标都不能再次写入。</summary>
    [Fact]
    public async Task Reopen_PreservesProofAndGuardsAgainstOldOffsetsAndRuleReexecution()
    {
        var journal = new SonnetDbReceiptJournal(FilePath, compactAcknowledged: true);
        var batch = Batch(1_650_000_002, 1_650_000_009);
        await Submit(journal, batch);
        Complete(batch);
        var ledger = new SonnetDbRuleLedger(FilePath);
        ledger.RecordNoRules([(_tenant, _device, "other-topic:1", "unrelated")], Token);
        journal.AcknowledgeThrough(Topic, 1_650_000_002, Token);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Throws<ArgumentException>(() => journal.AcknowledgeThrough(Topic + ".recovery", 1_650_000_009, Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            journal.AcknowledgeThrough(Topic, 1_650_000_009, new CancellationToken(true)));
        Assert.Equal(1_650_000_002, Scalar("SELECT AckThrough FROM ReceiptRetention"));
        journal.AcknowledgeThrough(Topic, 1_650_000_009, Token);
        var reopened = new SonnetDbReceiptJournal(FilePath, true);
        reopened.AcknowledgeThrough(Topic, 1_650_000_009, Token);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM RuleExecution WHERE MessageId='other-topic:1'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM RuleExecution"));
        using (var connection = SonnetDbJournalConnection.Open(FilePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT BatchId,FirstOffset,LastOffset,PointCount,PayloadSha256,EntrySha256,AckThrough FROM ReceiptProof
                """;
            using var row = command.ExecuteReader();
            Assert.True(row.Read());
            Assert.Equal(batch.BatchId.ToString("D"), row.GetString(0));
            Assert.Equal(1_650_000_002, row.GetInt64(1));
            Assert.Equal(1_650_000_009, row.GetInt64(2));
            Assert.Equal(2, row.GetInt32(3));
            Assert.Equal(Convert.FromHexString(batch.PayloadSha256), (byte[])row[4]);
            Assert.Equal(32, ((byte[])row[5]).Length);
            Assert.Equal(1_650_000_009, row.GetInt64(6));
            Assert.False(row.Read());
        }
        Assert.Throws<InvalidDataException>(() => new SonnetDbReceiptJournal(FilePath));
        Assert.Throws<InvalidDataException>(() => reopened.AcknowledgeThrough(Topic, 1, Token));
        using var handler = new Replies(batch, "confirmed");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") };
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.WriteAsync(client, "db", null, batch, true, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reopened.WriteAsync(client, "db", null, Batch(1_650_000_010, 1_650_000_002), true, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reopened.WriteAsync(client, "db", null, Batch(1_650_000_010), false, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.WriteAsync(client, "db", null,
            Create(batch.BatchId, $"sonnetmq:telemetry:{Topic}:1650000010"), true, Token));
        Assert.Equal(0, handler.Posts);
        var calls = 0;
        await Assert.ThrowsAsync<SqliteException>(() => ledger.ExecuteOnceAsync(_tenant, _device, batch.Sources[0].MessageId,
            "fingerprint", () => { calls++; return Task.CompletedTask; }, Token));
        Assert.Equal(0, calls);
        var next = Batch(1_650_000_010);
        await Submit(reopened, next);
        Complete(next);
        reopened.AcknowledgeThrough(Topic, 1_650_000_010, Token);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE AckThrough IS NOT NULL"));
    }

    /// <summary>即使调用方传入更大 ACK，未知、拒绝、未完成规则和缺失规则凭证都保留整批。</summary>
    [Theory]
    [InlineData("unknown")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("started")]
    public async Task IncompleteBatch_NeverDropsEvidence(string reason)
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var batch = Batch(44, 45);
        await Submit(journal, batch, reason is "failed" or "unknown" ? reason : "confirmed");
        var ledger = new SonnetDbRuleLedger(FilePath);
        var first = batch.Sources[0];
        ledger.RecordNoRules([(_tenant, _device, first.MessageId, "fp")], Token);
        if (reason == "started")
            await Assert.ThrowsAsync<IOException>(() => ledger.ExecuteOnceAsync(_tenant, _device, batch.Sources[1].MessageId,
                "fp", () => throw new IOException(), Token));
        var next = Batch(46);
        await Submit(journal, next);
        Complete(next);
        journal.AcknowledgeThrough(Topic, 46, Token);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM RuleExecution WHERE Status='completed'"));
        Assert.Equal(reason == "started" ? 1 : 0, Scalar("SELECT COUNT(*) FROM RuleExecution WHERE Status='started'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE FirstOffset=46 AND AckThrough=46"));
    }

    [Fact]
    public async Task OnePass_IsBoundedAndCanResumeAtSameWatermark()
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        using var lease = SonnetDbJournalConnection.Open(FilePath);
        for (int i = 0; i < 33; i++)
        {
            Token.ThrowIfCancellationRequested();
            var batch = Batch(i);
            await Submit(journal, batch);
            Complete(batch);
        }
        journal.AcknowledgeThrough(Topic, 32, Token);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(32, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE AckThrough=32"));
        new SonnetDbReceiptJournal(FilePath, true).AcknowledgeThrough(Topic, 32, Token);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(33, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE AckThrough=32"));
    }

    [Fact]
    public async Task DeleteFailure_RollsBackWatermarkAndAllDetails()
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var batch = Batch(8, 9);
        await Submit(journal, batch);
        Complete(batch);
        using (var connection = SonnetDbJournalConnection.Open(FilePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER prevent_delete BEFORE DELETE ON ReceiptBatch
                BEGIN SELECT RAISE(ABORT,'simulated IO failure'); END;
                """;
            command.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => journal.AcknowledgeThrough(Topic, 9, Token));
        Assert.Equal(-1, Scalar("SELECT AckThrough FROM ReceiptRetention"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM RuleExecution"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE AckThrough IS NOT NULL"));
    }

    /// <summary>最近确认的批次即使有内存快照也要重新验摘要，损坏时整个确认事务回滚。</summary>
    [Theory]
    [InlineData("UPDATE ReceiptBatch SET Payload=zeroblob(length(Payload))")]
    [InlineData("UPDATE ReceiptBatch SET Entry=zeroblob(length(Entry))")]
    [InlineData("UPDATE ReceiptBatch SET EntrySha256=zeroblob(32)")]
    public async Task ConfirmedBatch_CorruptionPreventsCompaction(string damage)
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var batch = Batch(88, 89);
        await Submit(journal, batch);
        Complete(batch);
        using (var connection = SonnetDbJournalConnection.Open(FilePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = damage;
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        Assert.Throws<InvalidDataException>(() => journal.AcknowledgeThrough(Topic, 89, Token));
        Assert.Equal(-1, Scalar("SELECT AckThrough FROM ReceiptRetention"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM RuleExecution"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptProof WHERE AckThrough IS NULL"));
    }

    /// <summary>同位数内的旧来源以及跨十进制位数的旧来源，都必须逐条检查，不能按新批重发。</summary>
    [Theory]
    [InlineData(100, 101, 102)]
    [InlineData(99, 100, 101)]
    public async Task Overlap_RetainsKnownSourceWithoutResubmission(long first, long middle, long last)
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var original = Batch(middle);
        await Submit(journal, original);
        var mixed = Batch(first, middle, last);
        var expected = Batch(first, last);
        using var replies = new RebatchedReply(expected);
        using var client = new HttpClient(replies) { BaseAddress = new Uri("http://receipts.test/") };
        var result = await journal.WriteAsync(client, "db", null, mixed, true, Token);
        Assert.Equal(SonnetDbPointReceiptAction.Complete, result.Action);
        Assert.Equal(mixed.Sources, result.Items.Select(item => item.Source));
        Assert.Equal(1, replies.Posts);
        Assert.Equal(3, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
    }

    private sealed class RebatchedReply(SonnetDbPointReceiptBatch expected) : HttpMessageHandler
    {
        internal int Posts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(1, ++Posts);
            Assert.Equal(expected.Payload.ToArray(), await request.Content!.ReadAsByteArrayAsync(token));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    batchId = Guid.Parse(request.RequestUri!.Segments[^1]),
                    payloadSha256 = expected.PayloadSha256,
                    items = expected.Sources.Select((_, index) => new { index, status = "confirmed" })
                }))
            };
        }
    }

    [Fact]
    public async Task LegacyJournal_CannotEnableCompactionOrDeleteExistingRecords()
    {
        var legacy = new SonnetDbReceiptJournal(FilePath);
        var batch = Batch(5);
        await Submit(legacy, batch);
        Complete(batch);
        legacy.AcknowledgeThrough(Topic, 5, Token);
        Assert.Throws<InvalidDataException>(() => new SonnetDbReceiptJournal(FilePath, true));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptBatch"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM ReceiptSource"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM RuleExecution"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='ReceiptRetention'"));
    }

    [Theory]
    [InlineData("sonnetmq:telemetry:other:7")]
    [InlineData("sonnetmq:telemetry:" + Topic + ":007")]
    [InlineData("sonnetmq:telemetry:" + Topic + ":7\0")]
    [InlineData("sonnetmq:telemetry:" + Topic + ":-1")]
    [InlineData("sonnetmq:telemetry:" + Topic + ":9223372036854775808")]
    public async Task NonCanonicalIdentity_IsRejectedBeforeSending(string key)
    {
        var journal = new SonnetDbReceiptJournal(FilePath, true);
        var batch = Create(Guid.NewGuid(), key);
        using var replies = new Replies(batch, "confirmed");
        using var client = new HttpClient(replies) { BaseAddress = new Uri("http://receipts.test/") };
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.WriteAsync(client, "db", null, batch, true, Token));
        Assert.Equal(0, replies.Posts);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _directory.Refresh();
        if (_directory.LinkTarget == null && _directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _directory.Name.StartsWith("iotsharp-retention-", StringComparison.Ordinal))
        {
            foreach (var suffix in new[] { "", "-shm", "-wal", "-journal" })
            {
                var file = Path.GetFullPath(FilePath + suffix);
                if (Path.GetDirectoryName(file) == _directory.FullName)
                    File.Delete(file);
            }
            _directory.Delete();
        }
    }
}
