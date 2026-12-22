using System.Data.Common;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SonnetDB.Data;
using SonnetDB.Data.Kv;

namespace IoTSharp.InboxMigration;

/// <summary>一次性归档停写的压缩回执账本。仅当所有数据块已读回时发布清单，不改变任何消费位点。</summary>
internal static class Program
{
    private const string Space = "iotsharp_inbox_archive_v1";
    private const string Prefix = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:";
    private const int MaxPages = 4096;
    private static string _stage = "arguments";
    private sealed record Table(string Name, string Columns, string Order, int PageSize, int MaxRows);
    private sealed record Page(string Key, int Rows, int Bytes, string Sha256, int GzipBytes, string GzipSha256);

    // 显式列顺序和 WITHOUT ROWID 主键顺序保证重跑生成相同页面。二进制列在 JSON 行中保留为 Base64。
    private static readonly Table[] Tables =
    [
        new("ReceiptRetention", "Id,JournalId,Endpoint,DatabaseName,Backfill,AckThrough", "Id", 1, 1),
        new("ReceiptProof", "BatchId,FirstOffset,LastOffset,PointCount,PayloadSha256,EntrySha256,AckThrough",
            "BatchId", 4096, 4_000_000),
        new("ReceiptBatch", "BatchId,Payload,Entry,EntrySha256", "BatchId", 1, 1024),
        new("ReceiptSource", "MessageId,OriginalIndex,BatchId,PointIndex,TenantId,DeviceId",
            "MessageId,OriginalIndex", 2048, 655_360),
        new("RuleExecution", "TenantId,DeviceId,MessageId,Fingerprint,Status,StartedAtUnixMs,CompletedAtUnixMs",
            "TenantId,DeviceId,MessageId", 2048, 655_360),
        new("RuleExecutionReview", "DecisionId,BatchId,PayloadSha256,TenantId,DeviceId,MessageId,Fingerprint,StartedAtUnixMs,ReviewedAtUnixMs,Disposition",
            "DecisionId", 256, 4096)
    ];

    /// <summary>仅接收快照文件和原消费组下一位点。凭据只从容器环境读取，错误输出不含 SQL、正文或连接参数。</summary>
    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !File.Exists(args[0])
            || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var next) || next < 1)
        {
            Console.Error.WriteLine("usage: IoTSharp.InboxMigration <snapshot> <next-offset>");
            return 2;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; timeout.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            _stage = "target";
            var target = Target();
            _stage = "read-only-snapshot";
            var file = new FileInfo(args[0]);
            Check(file.Length is > 0 and <= 536_870_912);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file.FullName, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
            }.ConnectionString);
            db.Open();
            using var tx = db.BeginTransaction(deferred: true);
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            _stage = "integrity";
            cmd.CommandText = "PRAGMA integrity_check(1)";
            Check(cmd.ExecuteScalar() is "ok");
            cmd.CommandText = "PRAGMA foreign_key_check";
            Check(cmd.ExecuteScalar() is null);

            _stage = "watermark";
            cmd.CommandText = "SELECT JournalId,Endpoint,DatabaseName,AckThrough,Backfill FROM ReceiptRetention WHERE Id=1";
            string journal;
            int backfill;
            using (var reader = cmd.ExecuteReader())
            {
                Check(reader.Read());
                journal = Guid.ParseExact(reader.GetString(0), "D").ToString("D");
                Check(journal != Guid.Empty.ToString("D") && reader.GetInt64(3) == next - 1);
                Check(reader.GetString(1) == new Uri(target.ResolveBaseUrl()).AbsoluteUri.TrimEnd('/')
                    && reader.GetString(2) == target.ResolveDatabase());
                backfill = reader.GetInt32(4);
                Check(backfill is 0 or 1);
            }

            // 首次远程写之前在同一个只读事务中确认没有悬挂状态，保留异常明细及原审批。
            var counts = new Dictionary<string, int>();
            foreach (var table in Tables)
            {
                token.ThrowIfCancellationRequested();
                _stage = "count-" + table.Name;
                cmd.CommandText = $"SELECT count(*) FROM (SELECT 1 FROM {table.Name} LIMIT {table.MaxRows + 1})";
                var count = checked((int)(long)cmd.ExecuteScalar()!);
                Check(count <= table.MaxRows);
                counts.Add(table.Name, count);
            }
            Validate(cmd, counts, target, backfill, next, token);
            Console.WriteLine($"validated next={next} started=0 pending=0 unknown=0 ahead=0 counts={JsonSerializer.Serialize(counts)}");

            _stage = "open-archive";
            using var kv = new SndbKvClient(target.ConnectionString);
            var sealedArchive = await kv.GetAsync(Space, journal, "manifest", token) is not null;
            var pages = new List<Page>();
            foreach (var table in Tables)
            {
                token.ThrowIfCancellationRequested();
                _stage = "archive-" + table.Name;
                await ArchiveAsync(cmd, kv, journal, table, counts[table.Name], pages, sealedArchive, token);
            }
            _stage = "manifest";
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Format = 1, JournalId = journal, NextOffset = next, AckThrough = next - 1,
                Encoding = "gzip-json-arrays-base64-blobs", Counts = counts, Pages = pages
            });
            await StoreAsync(kv, journal, "manifest", manifest, sealedArchive, token);
            Console.WriteLine($"verified journal={journal} next={next} pages={pages.Count} manifestSha256={Hash(manifest)}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"migration-failed stage={_stage} type={ex.GetType().Name}");
            return token.IsCancellationRequested ? 124 : 3;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    /// <summary>按 SonnetDBStorage.ParseStorageOptions 的白名单剔除应用专用项，限定同一远程库。</summary>
    private static SndbConnectionStringBuilder Target()
    {
        var settings = new DbConnectionStringBuilder
        {
            ConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__TelemetryStorage")
                ?? throw new InvalidOperationException()
        };
        string[] options = ["Measurement", "MeasurementName", "MeasurementPrefix", "AutoCreate", "SchemaCacheLimit",
            "SchemaCacheSize", "MaxSchemaCacheSize", "RemoteWriteBatchSize", "RemoteGroupByDevice"];
        foreach (var key in options)
            settings.Remove(key);
        var target = new SndbConnectionStringBuilder(settings.ConnectionString)
        {
            Protocol = SndbTransportProtocol.Rest, Timeout = 15
        };
        Check(target.ResolveMode() == SndbProviderMode.Remote && !string.IsNullOrWhiteSpace(target.ResolveDatabase())
            && string.IsNullOrWhiteSpace(target.Username) && !string.IsNullOrWhiteSpace(target.Token)
            && new Uri(target.ResolveBaseUrl()) is { Scheme: "http" or "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 });
        return target;
    }

    /// <summary>验证成功证明、异常批次原文摘要、来源逐点映射和规则状态。关联查询只使用现有主键或批次索引。</summary>
    private static void Validate(SqliteCommand cmd, Dictionary<string, int> counts, SndbConnectionStringBuilder target,
        int backfill, long next, CancellationToken token)
    {
        _stage = "proof";
        cmd.Parameters.AddWithValue("$next", next);
        cmd.CommandText = """
            SELECT 1 FROM ReceiptProof WHERE AckThrough IS NULL OR AckThrough >= $next OR LastOffset > AckThrough
              OR FirstOffset < 0 OR LastOffset - FirstOffset < PointCount - 1 OR PointCount NOT BETWEEN 1 AND 640
              OR length(PayloadSha256) <> 32 OR length(EntrySha256) <> 32 OR length(BatchId) <> 36 LIMIT 1
            """;
        Check(cmd.ExecuteScalar() is null);
        cmd.Parameters.Clear();
        _stage = "rule-state";
        cmd.CommandText = "SELECT 1 FROM RuleExecution WHERE Status <> 'completed' OR CompletedAtUnixMs IS NULL LIMIT 1";
        Check(cmd.ExecuteScalar() is null);
        _stage = "review";
        cmd.CommandText = """
            SELECT 1 FROM RuleExecutionReview r WHERE NOT EXISTS
            (SELECT 1 FROM ReceiptProof p WHERE p.BatchId=r.BatchId AND p.PayloadSha256=r.PayloadSha256
                AND r.MessageId=$prefix || p.FirstOffset) LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$prefix", Prefix);
        Check(cmd.ExecuteScalar() is null);
        cmd.Parameters.Clear();
        _stage = "rule-offset";
        cmd.CommandText = $"SELECT MessageId FROM RuleExecution LIMIT {counts["RuleExecution"] + 1}";
        using (var rules = cmd.ExecuteReader())
        {
            for (var i = 0; i < counts["RuleExecution"]; i++)
            {
                token.ThrowIfCancellationRequested();
                Check(rules.Read());
                Offset(rules.GetString(0), next);
            }
            Check(!rules.Read());
        }

        _stage = "batch";
        using var sources = cmd.Connection!.CreateCommand();
        sources.Transaction = cmd.Transaction;
        sources.CommandText = """
            SELECT PointIndex,MessageId,OriginalIndex,TenantId,DeviceId FROM ReceiptSource INDEXED BY ReceiptSourceBatch
            WHERE BatchId=$id ORDER BY PointIndex LIMIT 641
            """;
        var id = sources.Parameters.Add("$id", SqliteType.Text);
        cmd.CommandText = $"SELECT BatchId,Entry,Payload,EntrySha256 FROM ReceiptBatch LIMIT {counts["ReceiptBatch"] + 1}";
        using var batches = cmd.ExecuteReader();
        var total = 0;
        for (var b = 0; b < counts["ReceiptBatch"]; b++)
        {
            token.ThrowIfCancellationRequested();
            Check(batches.Read());
            id.Value = batches.GetString(0);
            var entry = (byte[])batches[1];
            var payload = (byte[])batches[2];
            Check(entry.Length <= 2 * 1024 * 1024 && payload.Length <= 1024 * 1024
                && SHA256.HashData(entry).AsSpan().SequenceEqual((byte[])batches[3]));
            using var original = JsonDocument.Parse(entry);
            var saved = original.RootElement;
            Check(saved.GetProperty("BatchId").GetGuid() == Guid.ParseExact(batches.GetString(0), "D")
                && saved.GetProperty("Measurement").ValueKind == JsonValueKind.Null
                && saved.GetProperty("Endpoint").GetString() == new Uri(target.ResolveBaseUrl()).AbsoluteUri.TrimEnd('/')
                && saved.GetProperty("Database").GetString() == target.ResolveDatabase()
                && saved.GetProperty("Backfill").GetBoolean() == (backfill == 1)
                && string.Equals(saved.GetProperty("PayloadSha256").GetString(), Hash(payload), StringComparison.OrdinalIgnoreCase));
            var result = saved.GetProperty("Result");
            var items = result.GetProperty("Items");
            using var body = JsonDocument.Parse(payload);
            var points = body.RootElement.GetProperty("points");
            Check(result.GetProperty("Action").GetInt32() == 1 && items.GetArrayLength() is > 0 and <= 640
                && items.GetArrayLength() == points.GetArrayLength());
            using var rows = sources.ExecuteReader();
            long last = -1;
            for (var i = 0; i < items.GetArrayLength(); i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                var source = item.GetProperty("Source");
                Check(item.GetProperty("Status").GetInt32() is 1 or 2 && rows.Read());
                var message = rows.GetString(1);
                var offset = Offset(message, next);
                Check(offset > last && rows.GetInt32(0) == i && rows.GetInt32(2) == 0
                    && source.GetProperty("OriginalIndex").GetInt32() == 0 && source.GetProperty("MessageId").GetString() == message
                    && source.GetProperty("TenantId").GetString() == rows.GetString(3)
                    && source.GetProperty("DeviceId").GetString() == rows.GetString(4)
                    && points[i].GetProperty("fields").GetProperty("__iotsharp_ingestion_key").GetString() == message);
                last = offset;
                total++;
            }
            Check(!rows.Read());
        }
        Check(!batches.Read() && total == counts["ReceiptSource"]);
    }

    private static long Offset(string message, long next)
    {
        Check(message.StartsWith(Prefix, StringComparison.Ordinal));
        long offset = long.Parse(message.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture);
        Check(offset < next && message == Prefix + offset.ToString(CultureInfo.InvariantCulture));
        return offset;
    }

    /// <summary>使用主键顺序的单个前向游标分块，避免每页 OFFSET 重扫。每页先压缩，再核对远端完整字节。</summary>
    private static async Task ArchiveAsync(SqliteCommand cmd, SndbKvClient kv, string journal, Table table,
        int count, List<Page> pages, bool sealedArchive, CancellationToken token)
    {
        cmd.CommandText = $"SELECT {table.Columns} FROM {table.Name} ORDER BY {table.Order} LIMIT {count + 1}";
        using var reader = cmd.ExecuteReader();
        var columns = table.Columns.Split(',');
        Check(reader.FieldCount == columns.Length);
        for (int start = 0; start < count; start += table.PageSize)
        {
            token.ThrowIfCancellationRequested();
            Check(pages.Count < MaxPages);
            var rows = new object[Math.Min(count - start, table.PageSize)][];
            for (var i = 0; i < rows.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                Check(reader.Read());
                rows[i] = new object[columns.Length];
                Check(reader.GetValues(rows[i]) == columns.Length && !rows[i].Contains(DBNull.Value));
            }
            var data = JsonSerializer.SerializeToUtf8Bytes(new { Table = table.Name, Columns = columns, Rows = rows });
            Check(data.Length <= 8 * 1024 * 1024);
            using var buffer = new MemoryStream();
            using (var zip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(data);
            var compressed = buffer.ToArray();
            var key = FormattableString.Invariant($"{table.Name}/{start / table.PageSize:D6}");
            await StoreAsync(kv, journal, key, compressed, sealedArchive, token);
            pages.Add(new(key, rows.Length, data.Length, Hash(data), compressed.Length, Hash(compressed)));
            if (pages.Count % 32 == 0 || start + rows.Length == count)
                Console.WriteLine($"verified table={table.Name} rows={start + rows.Length}/{count} pages={pages.Count}");
        }
        Check(!reader.Read());
    }

    /// <summary>已存在的数据和不确定写入均按字节对账。禁止覆盖、重发、补齐已封存清单中的缺块。</summary>
    private static async Task StoreAsync(SndbKvClient kv, string journal, string key, byte[] value,
        bool sealedArchive, CancellationToken token)
    {
        var saved = await kv.GetAsync(Space, journal, key, token);
        if (saved is null)
        {
            Check(!sealedArchive);
            try
            {
                await kv.CompareAndSetAsync(Space, journal, key, 0, value, cancellationToken: token);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
            {
                // 请求可能已落盘，只允许查询本键，绝不重复发送。
            }
            saved = await kv.GetAsync(Space, journal, key, token);
        }
        Check(saved is { Version: > 0, ExpiresAtUtc: null } && saved.Value.AsSpan().SequenceEqual(value));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void Check(bool valid)
    {
        if (!valid)
            throw new InvalidDataException();
    }
}
