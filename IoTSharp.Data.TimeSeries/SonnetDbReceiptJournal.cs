using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace IoTSharp.Storage;

/// <summary>为逐点回执和规则凭证打开本机持久库。禁止使用内存、临时或共享网络路径。</summary>
internal static class SonnetDbJournalConnection
{
    /// <summary>返回由调用方释放的短连接。提交必须同步落盘，写锁竞争超过五秒则向上游报告失败。</summary>
    internal static SqliteConnection Open(string journalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (!Path.IsPathFullyQualified(journalPath) || journalPath.StartsWith(@"\\", StringComparison.Ordinal)
            || journalPath.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("请指定本机持久卷上的绝对文件路径。", nameof(journalPath));
        var path = Path.GetFullPath(journalPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 5, ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            using var settings = connection.CreateCommand();
            settings.CommandText = "PRAGMA journal_mode=WAL";
            if (!string.Equals(settings.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("本地凭证库无法启用 WAL。");
            settings.CommandText = "PRAGMA synchronous=FULL";
            settings.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

/// <summary>以原始消息及点序号为稳定身份。即使重启后批次边界变化，已登记的点也只能按原批对账。</summary>
internal sealed class SonnetDbReceiptJournal(string journalPath)
{
    /// <summary>SQLite 中保存的回执快照。无参构造供 System.Text.Json 在进程重启后恢复。</summary>
    internal sealed class Entry
    {
        public Guid BatchId { get; set; }
        public string Endpoint { get; set; } = string.Empty;
        public string Database { get; set; } = string.Empty;
        public string Measurement { get; set; } = string.Empty;
        public bool Backfill { get; set; }
        public string PayloadSha256 { get; set; } = string.Empty;
        public SonnetDbPointReceiptResult Result { get; set; } =
            new(SonnetDbPointReceiptAction.Query, Array.Empty<SonnetDbPointReceiptItem>());

        public Entry() { }

        internal Entry(Guid batchId, string endpoint, string database, string measurement,
            bool backfill, string payloadSha256, SonnetDbPointReceiptResult result)
        {
            BatchId = batchId;
            Endpoint = endpoint;
            Database = database;
            Measurement = measurement;
            Backfill = backfill;
            PayloadSha256 = payloadSha256;
            Result = result;
        }
    }

    private readonly record struct Position(int Input, int Saved);

    /// <summary>
    /// 先在本地原子登记请求原文、来源和首次提交权，再向目标发送。已登记的标识永不再次 POST，
    /// 即便上次恰好在本地提交与实际发送之间退出。按本次输入顺序返回结果，冲突时禁止确认。
    /// </summary>
    internal async Task<SonnetDbPointReceiptResult> WriteAsync(HttpClient client, string database, string measurement,
        SonnetDbPointReceiptBatch batch, bool backfill, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (client.BaseAddress is not { Scheme: "http" or "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } address)
            throw new ArgumentException("需要不含用户凭据的服务地址。", nameof(client));
        var endpoint = address.AbsoluteUri.TrimEnd('/');
        var candidate = SonnetDbPointReceiptBatch.Prepare(database, measurement, batch.BatchId, batch.Sources, batch.Payload);
        if (candidate.Path != batch.Path || candidate.PayloadSha256 != batch.PayloadSha256
            || batch.Sources.DistinctBy(s => (s.MessageId, s.OriginalIndex)).Count() != batch.Sources.Count)
            return Conflict();

        using var connection = SonnetDbJournalConnection.Open(journalPath);
        var output = new SonnetDbPointReceiptItem[batch.Sources.Count];
        var pending = new Dictionary<Guid, List<Position>>();
        var fresh = new List<int>();
        SonnetDbPointReceiptBatch? submission = null;

        // 先取得写锁再检查来源。其它连接只有在提交后才会看到这次登记，网络往返不占用写锁。
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            EnsureSchema(connection, transaction);
            var existing = FindOwners(connection, transaction, batch, fresh, token);
            using var input = JsonDocument.Parse(candidate.Payload);
            var points = input.RootElement.GetProperty("points");
            foreach (var (id, positions) in existing)
            {
                token.ThrowIfCancellationRequested();
                var (entry, saved) = Load(connection, transaction, id);
                if (entry.Endpoint != endpoint || entry.Database != database || entry.Measurement != measurement
                    || entry.Backfill != backfill
                    || entry.Result.Action == SonnetDbPointReceiptAction.Conflict
                    || (id == candidate.BatchId && (entry.PayloadSha256 != candidate.PayloadSha256
                        || !saved.Sources.SequenceEqual(candidate.Sources))))
                    return Conflict();
                using var original = JsonDocument.Parse(saved.Payload);
                var savedPoints = original.RootElement.GetProperty("points");
                foreach (var (index, offset) in positions)
                {
                    if ((uint)offset >= (uint)saved.Sources.Count || saved.Sources[offset] != batch.Sources[index]
                        || points[index].GetRawText() != savedPoints[offset].GetRawText())
                        return Conflict();
                    output[index] = entry.Result.Items[offset];
                    if (output[index].Status == SonnetDbPointReceiptStatus.Unknown)
                        pending[id] = positions;
                }
            }
            if (!existing.ContainsKey(candidate.BatchId))
            {
                using var check = connection.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = "SELECT 1 FROM ReceiptBatch WHERE BatchId=$id";
                check.Parameters.AddWithValue("$id", candidate.BatchId.ToString("D"));
                if (check.ExecuteScalar() is not null)
                    return Conflict();
            }
            if (fresh.Count != 0)
            {
                submission = fresh.Count == output.Length ? candidate : SonnetDbPointReceiptBatch.Prepare(
                    database, measurement, Guid.NewGuid(), fresh.Select(i => batch.Sources[i]).ToArray(),
                    Encoding.UTF8.GetBytes("{\"precision\":\"ms\",\"points\":[" +
                        string.Join(",", fresh.Select(i => points[i].GetRawText())) + "]}"));
                var entry = new Entry(submission.BatchId, endpoint, database, measurement, backfill,
                    submission.PayloadSha256, submission.Reconcile(null, default));
                Save(connection, transaction, entry, submission);
                IndexSources(connection, transaction, submission, token);
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        if (submission is not null)
        {
            var posted = await submission.PostAsync(client, backfill, token).ConfigureAwait(false);
            var result = Record(connection, submission.BatchId, posted);
            if (result.Action == SonnetDbPointReceiptAction.Query)
            {
                var queried = await submission.QueryAsync(client, token).ConfigureAwait(false);
                result = Record(connection, submission.BatchId, queried);
            }
            if (result.Action == SonnetDbPointReceiptAction.Conflict)
                return Conflict();
            for (int i = 0; i < fresh.Count; ++i)
                output[fresh[i]] = result.Items[i];
        }
        foreach (var (id, positions) in pending)
        {
            token.ThrowIfCancellationRequested();
            // 每次只恢复一个原批，避免改批后同时持有数百份原文。
            var (entry, original) = Load(connection, null, id);
            var result = entry.Result;
            if (result.Action == SonnetDbPointReceiptAction.Query)
                result = Record(connection, id, await original.QueryAsync(client, token).ConfigureAwait(false));
            if (result.Action == SonnetDbPointReceiptAction.Conflict)
                return Conflict();
            foreach (var (index, offset) in positions)
                output[index] = result.Items[offset];
        }
        var action = output.Any(i => i.Status == SonnetDbPointReceiptStatus.Unknown)
            ? SonnetDbPointReceiptAction.Query : SonnetDbPointReceiptAction.Complete;
        return new(action, Array.AsReadOnly(output));

        SonnetDbPointReceiptResult Conflict() => batch.Reconcile(HttpStatusCode.Conflict, default);
    }

    private static void EnsureSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ReceiptBatch(
                BatchId TEXT PRIMARY KEY, Payload BLOB NOT NULL, Entry BLOB NOT NULL, EntrySha256 BLOB NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS ReceiptSource(
                MessageId TEXT NOT NULL, OriginalIndex INTEGER NOT NULL,
                BatchId TEXT NOT NULL REFERENCES ReceiptBatch(BatchId), PointIndex INTEGER NOT NULL,
                PRIMARY KEY(MessageId, OriginalIndex)
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>消息身份包含原始主题和位点。租户与设备随后参与校验，避免变更业务身份后绕过查重。</summary>
    private static Dictionary<Guid, List<Position>> FindOwners(SqliteConnection connection, SqliteTransaction transaction,
        SonnetDbPointReceiptBatch batch, List<int> fresh, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT BatchId, PointIndex FROM ReceiptSource WHERE MessageId=$message AND OriginalIndex=$point";
        var message = command.Parameters.Add("$message", SqliteType.Text);
        var point = command.Parameters.Add("$point", SqliteType.Integer);
        var result = new Dictionary<Guid, List<Position>>();
        for (int i = 0; i < batch.Sources.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            message.Value = batch.Sources[i].MessageId;
            point.Value = batch.Sources[i].OriginalIndex;
            using var row = command.ExecuteReader();
            if (!row.Read())
            {
                fresh.Add(i);
                continue;
            }
            // SQLite TEXT 不保证由 provider 直接转 Guid，统一按 D 格式解析以避免跨版本行为差异。
            if (!Guid.TryParse(row.GetString(0), out var id) || id == Guid.Empty)
                throw new InvalidDataException("回执来源包含无效批次标识。");
            if (!result.TryGetValue(id, out var positions))
                result.Add(id, positions = []);
            positions.Add(new(i, row.GetInt32(1)));
        }
        return result;
    }

    private static void IndexSources(SqliteConnection connection, SqliteTransaction transaction,
        SonnetDbPointReceiptBatch batch, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO ReceiptSource(MessageId,OriginalIndex,BatchId,PointIndex) VALUES($message,$point,$id,$index)";
        command.Parameters.AddWithValue("$id", batch.BatchId.ToString("D"));
        var message = command.Parameters.Add("$message", SqliteType.Text);
        var point = command.Parameters.Add("$point", SqliteType.Integer);
        var index = command.Parameters.Add("$index", SqliteType.Integer);
        for (int i = 0; i < batch.Sources.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            message.Value = batch.Sources[i].MessageId;
            point.Value = batch.Sources[i].OriginalIndex;
            index.Value = i;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>重新读取最新结果后再合并，防止并发的过期 GET 响应覆盖已确认点。</summary>
    private static SonnetDbPointReceiptResult Record(SqliteConnection connection, Guid id, SonnetDbPointReceiptResult reply)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        var (entry, _) = Load(connection, transaction, id);
        var result = SonnetDbPointReceiptBatch.Merge(entry.Result, reply);
        if (entry.Result.Action != result.Action || !entry.Result.Items.SequenceEqual(result.Items))
            Save(connection, transaction, new Entry(entry.BatchId, entry.Endpoint, entry.Database,
                entry.Measurement, entry.Backfill, entry.PayloadSha256, result), null);
        transaction.Commit();
        return result;
    }

    /// <summary>原始字节只在首次登记写入。回执或来源发生意外损坏时，不能把这批数据当作未提交。</summary>
    private static void Save(SqliteConnection connection, SqliteTransaction transaction, Entry entry,
        SonnetDbPointReceiptBatch? initial)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = initial is null
            ? "UPDATE ReceiptBatch SET Entry=$entry, EntrySha256=$sha WHERE BatchId=$id"
            : "INSERT INTO ReceiptBatch(BatchId,Payload,Entry,EntrySha256) VALUES($id,$payload,$entry,$sha)";
        if (initial is not null)
            command.Parameters.AddWithValue("$payload", initial.Payload.ToArray());
        command.Parameters.AddWithValue("$id", entry.BatchId.ToString("D"));
        command.Parameters.AddWithValue("$entry", bytes);
        command.Parameters.AddWithValue("$sha", SHA256.HashData(bytes));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("未能保存唯一回执批次。");
    }

    private static (Entry Entry, SonnetDbPointReceiptBatch Batch) Load(SqliteConnection connection,
        SqliteTransaction? transaction, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Entry,EntrySha256,Payload FROM ReceiptBatch WHERE BatchId=$id";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new InvalidDataException("消息指向的回执批次缺失。");
        var bytes = (byte[])row[0];
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual((byte[])row[1])
            || JsonSerializer.Deserialize<Entry>(bytes) is not { } entry || entry.BatchId != id)
            throw new InvalidDataException("回执来源或结果校验失败。");
        var payload = (byte[])row[2];
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(payload)), entry.PayloadSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("回执原始请求校验失败。");
        var batch = SonnetDbPointReceiptBatch.Prepare(entry.Database, entry.Measurement, id,
            entry.Result.Items.Select(item => item.Source).ToArray(), payload);
        return (entry, batch);
    }
}
