using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoTSharp.Data;
using Microsoft.Data.Sqlite;

namespace IoTSharp.Storage;

/// <summary>为逐点回执和规则凭证打开本机持久库。禁止使用内存、临时或共享网络路径。</summary>
internal static class SonnetDbJournalConnection
{
    /// <summary>兼容未编入 JSON 表函数的本地 SQLite。仅在当前连接上探测，不跨账本缓存。</summary>
    internal static bool SupportsJsonEach(SqliteCommand command)
    {
        command.CommandText = "SELECT 1 FROM pragma_module_list WHERE name='json_each'";
        return command.ExecuteScalar() is not null;
    }

    /// <summary>在检查文件存在性或打开连接前排除相对路径和共享网络位置。</summary>
    internal static string LocalPath(string journalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (!Path.IsPathFullyQualified(journalPath) || journalPath.StartsWith(@"\\", StringComparison.Ordinal)
            || journalPath.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("请指定本机持久卷上的绝对文件路径。", nameof(journalPath));
        return Path.GetFullPath(journalPath);
    }

    /// <summary>返回由调用方释放的短连接。提交必须同步落盘，写锁竞争超过五秒则向上游报告失败。</summary>
    internal static SqliteConnection Open(string journalPath)
    {
        var path = LocalPath(journalPath);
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
            settings.CommandText = "PRAGMA synchronous=FULL;";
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
internal sealed class SonnetDbReceiptJournal
{
    private const string MainTopic = "iotsharp.services.datastream.telemetrydata";
    private const string KeyPrefix = "sonnetmq:telemetry:" + MainTopic + ":";
    private readonly string journalPath;
    private readonly string? _compactId;
    private readonly TimeSpan _operationTimeout;
    private volatile VerifiedEntry? _recentConfirmation;

    /// <summary>压缩模式只能独占新文件，重开时必须使用相同模式。旧账本不做原地升级。</summary>
    internal SonnetDbReceiptJournal(string journalPath, bool compactAcknowledged = false, TimeSpan? operationTimeout = null)
    {
        _operationTimeout = operationTimeout ?? TimeSpan.FromMinutes(1);
        if (_operationTimeout <= TimeSpan.Zero || _operationTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));
        this.journalPath = SonnetDbJournalConnection.LocalPath(journalPath);
        if (File.Exists(this.journalPath))
        {
            using var existing = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = this.journalPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
            }.ToString());
            existing.Open();
            _compactId = ReadMode(existing, null);
            if (compactAcknowledged != (_compactId != null))
                throw new InvalidDataException("逐点账本模式不匹配，禁止切换或改造已有文件。");
            return;
        }
        if (!compactAcknowledged)
            return;

        using var connection = SonnetDbJournalConnection.Open(journalPath);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master LIMIT 1";
        if (command.ExecuteScalar() != null)
            throw new InvalidDataException("压缩账本必须使用独立新文件。");
        _compactId = Guid.NewGuid().ToString("D");
        EnsureSchema(connection, transaction, compact: true);
        command.CommandText = """
            CREATE TABLE ReceiptRetention(
                Id INTEGER PRIMARY KEY CHECK(Id=1), JournalId TEXT NOT NULL,
                Endpoint TEXT, DatabaseName TEXT, Backfill INTEGER,
                AckThrough INTEGER NOT NULL CHECK(AckThrough>=-1)
            );
            INSERT INTO ReceiptRetention(Id,JournalId,AckThrough) VALUES(1,$id,-1);
            CREATE TABLE ReceiptProof(
                BatchId TEXT PRIMARY KEY, FirstOffset INTEGER NOT NULL, LastOffset INTEGER NOT NULL,
                PointCount INTEGER NOT NULL, PayloadSha256 BLOB NOT NULL, EntrySha256 BLOB NOT NULL,
                AckThrough INTEGER
            ) WITHOUT ROWID;
            CREATE INDEX ReceiptProofReady ON ReceiptProof(LastOffset) WHERE AckThrough IS NULL;
            CREATE UNIQUE INDEX ReceiptSourceBatch ON ReceiptSource(BatchId, PointIndex);
            """;
        command.Parameters.AddWithValue("$id", _compactId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>对照持久化模式，避免更换配置后用普通写入重新登记已压缩身份。</summary>
    private static string? ReadMode(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('ReceiptRetention','ReceiptProof')";
        long count = (long)command.ExecuteScalar()!;
        if (count == 0)
            return null;
        command.CommandText = "SELECT JournalId FROM ReceiptRetention WHERE Id=1";
        if (count != 2 || command.ExecuteScalar() is not string value || !Guid.TryParseExact(value, "D", out _))
            throw new InvalidDataException("逐点压缩账本标记无效，停止写入。");
        return value;
    }

    /// <summary>仅识别主遥测订阅的规范十进制位点，拒绝其他主题、前导零及同消息多点。</summary>
    private static long Offset(SonnetDbPointReceiptSource source)
    {
        if (source.OriginalIndex != 0 || !source.MessageId.StartsWith(KeyPrefix, StringComparison.Ordinal)
            || source.MessageId.AsSpan(KeyPrefix.Length).IndexOfAnyExceptInRange('0', '9') >= 0
            || !long.TryParse(source.MessageId.AsSpan(KeyPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long offset)
            || (source.MessageId.Length > KeyPrefix.Length + 1 && source.MessageId[KeyPrefix.Length] == '0'))
            throw new InvalidDataException("专用压缩账本仅接受主遥测的规范摄取身份。");
        return offset;
    }

    /// <summary>首次登记时绑定目标。消息即使被重新分批，也不能越过已确认水位重新投递。</summary>
    private void GuardSubmission(SqliteConnection connection, SqliteTransaction transaction, string endpoint,
        string database, string? measurement, bool backfill, SonnetDbPointReceiptBatch batch, CancellationToken token)
    {
        if (ReadMode(connection, transaction) != _compactId)
            throw new InvalidDataException("逐点账本文件或模式已改变。");
        if (_compactId == null)
            return;
        if (measurement != null)
            throw new InvalidDataException("压缩账本只接受多设备回执。");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$endpoint", endpoint);
        command.Parameters.AddWithValue("$database", database);
        command.Parameters.AddWithValue("$backfill", backfill);
        command.CommandText = """
            UPDATE ReceiptRetention SET Endpoint=$endpoint,DatabaseName=$database,Backfill=$backfill
            WHERE Id=1 AND Endpoint IS NULL;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            SELECT AckThrough FROM ReceiptRetention
            WHERE Id=1 AND Endpoint=$endpoint AND DatabaseName=$database AND Backfill=$backfill;
            """;
        if (command.ExecuteScalar() is not long through)
            throw new InvalidDataException("压缩账本的端点、数据库或写入类别与首次登记不符。");
        foreach (var source in batch.Sources)
        {
            token.ThrowIfCancellationRequested();
            var offset = Offset(source);
            if (offset <= through)
                throw new InvalidDataException("原始位点已确认或来源顺序异常，禁止重投。");
            through = offset;
        }
        command.CommandText = "SELECT 1 FROM ReceiptProof WHERE BatchId=$batch AND AckThrough IS NOT NULL";
        command.Parameters.AddWithValue("$batch", batch.BatchId.ToString("D"));
        if (command.ExecuteScalar() != null)
            throw new InvalidDataException("已压缩的批次标识不能复用。");
    }

    /// <summary>SQLite 中保存的回执快照。无参构造供 System.Text.Json 在进程重启后恢复。</summary>
    internal sealed class Entry
    {
        public Guid BatchId { get; set; }
        public string Endpoint { get; set; } = string.Empty;
        public string Database { get; set; } = string.Empty;
        // 单表保存原表名。多表以 null 标识独立端点，目标表逐项绑定在已校验的请求原文中。
        public string? Measurement { get; set; } = string.Empty;
        public bool Backfill { get; set; }
        public string PayloadSha256 { get; set; } = string.Empty;
        public SonnetDbPointReceiptResult Result { get; set; } =
            new(SonnetDbPointReceiptAction.Query, Array.Empty<SonnetDbPointReceiptItem>());

        public Entry() { }

        internal Entry(Guid batchId, string endpoint, string database, string? measurement,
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
    internal async Task<SonnetDbPointReceiptResult> WriteAsync(HttpClient client, string database, string? measurement,
        SonnetDbPointReceiptBatch batch, bool backfill, CancellationToken cancellationToken,
        IReadOnlySet<string>? replayKeys = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_operationTimeout);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (client.BaseAddress is not { Scheme: "http" or "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } address)
            throw new ArgumentException("需要不含用户凭据的服务地址。", nameof(client));
        var endpoint = address.AbsoluteUri.TrimEnd('/');
        var candidate = batch.SnapshotForSubmission(database, measurement);
        if (candidate is null
            || batch.Sources.DistinctBy(s => (s.MessageId, s.OriginalIndex)).Count() != batch.Sources.Count)
            return Conflict();

        using var connection = SonnetDbJournalConnection.Open(journalPath);
        var output = new SonnetDbPointReceiptItem[batch.Sources.Count];
        var pending = new Dictionary<Guid, List<Position>>();
        var fresh = new List<int>();
        VerifiedEntry? submission = null;

        // 先取得写锁再检查来源。其它连接只有在提交后才会看到这次登记，网络往返不占用写锁。
        using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptRegister))
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            GuardSubmission(connection, transaction, endpoint, database, measurement, backfill, batch, token);
            if (_compactId == null)
                EnsureSchema(connection, transaction);
            var existing = FindOwners(connection, transaction, batch, fresh, token);
            // 旧 SQL 路径的恢复消息可能已落盘。没有原始账本不能把重投当作首次写入。
            if (replayKeys != null && fresh.Any(i => replayKeys.Contains(batch.Sources[i].MessageId)))
                throw new InvalidDataException("恢复消息缺少原始回执登记，需先核验写入和规则副作用。");
            // 全新批次会原样登记并发送，只有跨批重投才需要按点比对原文。
            using var input = existing.Count == 0 ? null : JsonDocument.Parse(candidate.Payload);
            var points = input?.RootElement.GetProperty("points") ?? default;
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
            if (measurement is null && fresh.Count != 0 && existing.Count != 0)
            {
                // 重拉可能把新消息拼到未决尾部。先查原批，不登记或提交越过该位置的新点。
                // 即使本次 GET 已补齐，后缀仍可在前缀 ACK 后按原位点拉取。
                int stop = Array.FindIndex(output, static item => item is { Status: not SonnetDbPointReceiptStatus.Confirmed });
                if (stop >= 0)
                {
                    var firstDeferred = fresh.FindIndex(i => i > stop);
                    if (firstDeferred >= 0)
                    {
                        for (int i = firstDeferred; i < fresh.Count; i++)
                        {
                            int index = fresh[i];
                            output[index] = new(batch.Sources[index], SonnetDbPointReceiptStatus.Unknown, null);
                        }
                        fresh.RemoveRange(firstDeferred, fresh.Count - firstDeferred);
                    }
                }
            }
            if (fresh.Count != 0)
            {
                var request = fresh.Count == output.Length ? candidate : SonnetDbPointReceiptBatch.Prepare(
                    database, measurement, Guid.NewGuid(), fresh.Select(i => batch.Sources[i]).ToArray(),
                    Encoding.UTF8.GetBytes("{\"precision\":\"ms\",\"points\":[" +
                        string.Join(",", fresh.Select(i => points[i].GetRawText())) + "]}"));
                var entry = new Entry(request.BatchId, endpoint, database, measurement, backfill,
                    request.PayloadSha256, request.Reconcile(null, default));
                submission = new(entry, request, Save(connection, transaction, entry, request));
                IndexSources(connection, transaction, request, token);
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        if (submission is not null)
        {
            var posted = await submission.Batch.PostAsync(client, backfill, token).ConfigureAwait(false);
            var result = Record(connection, submission.Batch.BatchId, posted, submission);
            if (result.Action == SonnetDbPointReceiptAction.Query)
                result = await QueryAndRecordAsync(submission.Batch, result).ConfigureAwait(false);
            if (result.Action == SonnetDbPointReceiptAction.Conflict)
                return Conflict();
            for (int i = 0; i < fresh.Count; ++i)
                output[fresh[i]] = result.Items[i];
        }
        foreach (var (id, positions) in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (token.IsCancellationRequested)
                break; // 后续原批在登记阶段已填入已知结果，未决点留给下一次 GET。
            // 每次只恢复一个原批，避免改批后同时持有数百份原文。
            var (entry, original) = Load(connection, null, id);
            var result = entry.Result;
            if (result.Action == SonnetDbPointReceiptAction.Query)
                result = await QueryAndRecordAsync(original, result).ConfigureAwait(false);
            if (result.Action == SonnetDbPointReceiptAction.Conflict)
                return Conflict();
            foreach (var (index, offset) in positions)
                output[index] = result.Items[offset];
        }
        cancellationToken.ThrowIfCancellationRequested();
        var action = output.Any(i => i.Status == SonnetDbPointReceiptStatus.Unknown)
            ? SonnetDbPointReceiptAction.Query : SonnetDbPointReceiptAction.Complete;
        return new(action, Array.AsReadOnly(output));

        SonnetDbPointReceiptResult Conflict() => batch.Reconcile(HttpStatusCode.Conflict, default);

        // POST 和 GET 共用账本期限。仅补查耗尽内部预算时沿用已登记的逐点结果，外部取消必须原样传递。
        async Task<SonnetDbPointReceiptResult> QueryAndRecordAsync(
            SonnetDbPointReceiptBatch request, SonnetDbPointReceiptResult saved)
        {
            SonnetDbPointReceiptResult queried;
            try
            {
                queried = await request.QueryAsync(client, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return saved;
            }
            return Record(connection, request.BatchId, queried);
        }
    }

    private static void EnsureSchema(SqliteConnection connection, SqliteTransaction transaction, bool compact = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 专用账本要求来源同时带租户和设备，旧写入器的缺列 INSERT 也无法取得首次提交权。
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS ReceiptBatch(
                BatchId TEXT PRIMARY KEY, Payload BLOB NOT NULL, Entry BLOB NOT NULL, EntrySha256 BLOB NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS ReceiptSource(
                MessageId TEXT NOT NULL, OriginalIndex INTEGER NOT NULL,
                BatchId TEXT NOT NULL REFERENCES ReceiptBatch(BatchId), PointIndex INTEGER NOT NULL,
                {(compact ? "TenantId TEXT NOT NULL, DeviceId TEXT NOT NULL," : "")}
                PRIMARY KEY(MessageId, OriginalIndex)
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>消息身份包含原始主题和位点。租户与设备随后参与校验，避免变更业务身份后绕过查重。</summary>
    private Dictionary<Guid, List<Position>> FindOwners(SqliteConnection connection, SqliteTransaction transaction,
        SonnetDbPointReceiptBatch batch, List<int> fresh, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var first = batch.Sources[0].MessageId;
        var last = batch.Sources[^1].MessageId;
        // GuardSubmission 已证明同一主主题、规范十进制且严格递增。位数相同才有字典序与数值序一致的保证。
        if (_compactId != null && first.Length == last.Length && batch.Sources.Count > 1)
        {
            command.CommandText = "SELECT 1 FROM ReceiptSource WHERE MessageId BETWEEN $first AND $last LIMIT 1";
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$last", last);
            if (command.ExecuteScalar() is null)
            {
                token.ThrowIfCancellationRequested();
                fresh.AddRange(Enumerable.Range(0, batch.Sources.Count));
                return [];
            }
            command.Parameters.Clear();
        }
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

    private void IndexSources(SqliteConnection connection, SqliteTransaction transaction,
        SonnetDbPointReceiptBatch batch, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // 专用账本的消息身份已校验为规范位点。一次展开刚登记的有序来源，不拼接 SQL，也不重新生成位点。
        if (_compactId != null && batch.Sources.Count >= 16 && SonnetDbJournalConnection.SupportsJsonEach(command))
        {
            command.CommandText = """
                INSERT INTO ReceiptSource(MessageId,OriginalIndex,BatchId,PointIndex,TenantId,DeviceId)
                SELECT json_extract(j.value,'$.Source.MessageId'), json_extract(j.value,'$.Source.OriginalIndex'),
                       b.BatchId, j.key, json_extract(j.value,'$.Source.TenantId'), json_extract(j.value,'$.Source.DeviceId')
                FROM ReceiptBatch b, json_each(CAST(b.Entry AS TEXT), '$.Result.Items') j
                WHERE b.BatchId=$id
                """;
            command.Parameters.AddWithValue("$id", batch.BatchId.ToString("D"));
            token.ThrowIfCancellationRequested();
            if (command.ExecuteNonQuery() != batch.Sources.Count)
                throw new InvalidDataException("回执来源登记数量不符。");
            return;
        }
        command.CommandText = "INSERT INTO ReceiptSource(MessageId,OriginalIndex,BatchId,PointIndex) VALUES($message,$point,$id,$index)";
        command.Parameters.AddWithValue("$id", batch.BatchId.ToString("D"));
        var message = command.Parameters.Add("$message", SqliteType.Text);
        var point = command.Parameters.Add("$point", SqliteType.Integer);
        var index = command.Parameters.Add("$index", SqliteType.Integer);
        SqliteParameter? device = null;
        if (_compactId != null)
        {
            command.CommandText = """
                INSERT INTO ReceiptSource(MessageId,OriginalIndex,BatchId,PointIndex,TenantId,DeviceId)
                VALUES($message,$point,$id,$index,$tenant,$device)
                """;
            command.Parameters.AddWithValue("$tenant", batch.Sources[0].TenantId.ToString("D"));
            device = command.Parameters.Add("$device", SqliteType.Text);
        }
        for (int i = 0; i < batch.Sources.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            message.Value = batch.Sources[i].MessageId;
            point.Value = batch.Sources[i].OriginalIndex;
            index.Value = i;
            if (device != null)
                device.Value = batch.Sources[i].DeviceId.ToString("D");
            command.ExecuteNonQuery();
        }
    }

    /// <summary>重新读取最新结果后再合并，防止并发的过期 GET 响应覆盖已确认点。</summary>
    private SonnetDbPointReceiptResult Record(SqliteConnection connection, Guid id, SonnetDbPointReceiptResult reply,
        VerifiedEntry? registered = null)
    {
        using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptRecord);
        using var transaction = connection.BeginTransaction(deferred: false);
        var (entry, batch) = Load(connection, transaction, id, registered);
        var result = SonnetDbPointReceiptBatch.Merge(entry.Result, reply);
        VerifiedEntry? confirmed = null;
        if (entry.Result.Action != result.Action || !entry.Result.Items.SequenceEqual(result.Items))
        {
            var updated = new Entry(entry.BatchId, entry.Endpoint, entry.Database,
                entry.Measurement, entry.Backfill, entry.PayloadSha256, result);
            var hash = Save(connection, transaction, updated, null);
            if (_compactId != null)
            {
                // 仅全成功批次进入按末位点排序的候选集。原文和逐项结果仍保留到主队列确认。
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.Parameters.AddWithValue("$id", id.ToString("D"));
                if (result.Action == SonnetDbPointReceiptAction.Complete
                    && result.Items.All(item => item.Status == SonnetDbPointReceiptStatus.Confirmed))
                {
                    confirmed = new(updated, batch, hash);
                    command.CommandText = """
                        INSERT INTO ReceiptProof(BatchId,FirstOffset,LastOffset,PointCount,PayloadSha256,EntrySha256)
                        SELECT BatchId,$first,$last,$count,$payload,EntrySha256 FROM ReceiptBatch WHERE BatchId=$id
                        """;
                    command.Parameters.AddWithValue("$first", Offset(result.Items[0].Source));
                    command.Parameters.AddWithValue("$last", Offset(result.Items[^1].Source));
                    command.Parameters.AddWithValue("$count", result.Items.Count);
                    command.Parameters.AddWithValue("$payload", Convert.FromHexString(entry.PayloadSha256));
                }
                else
                    command.CommandText = "DELETE FROM ReceiptProof WHERE BatchId=$id AND AckThrough IS NULL";
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        if (confirmed != null)
            _recentConfirmation = confirmed;
        return result;
    }

    /// <summary>
    /// 主队列确认成功后推进本地水位。仅压缩已确认且所有规则均完成的整批，保留批次 UUID、原文摘要、
    /// 包含完整有序来源及结果的 Entry 摘要、位点范围和点数。释放的 SQLite 页由后续写入复用。
    /// </summary>
    /// <param name="topic">实际确认的主遥测主题，禁止使用恢复主题的位点。</param>
    /// <param name="offset">已确认的最后一个位点，含该条，不能传入下一消费位点。</param>
    /// <param name="token">取消时整笔事务回滚，下次正常 ACK 可继续处理。</param>
    internal void AcknowledgeThrough(string topic, long offset, CancellationToken token)
    {
        if (_compactId == null)
            return;
        using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptCompact);
        if (topic != MainTopic || offset < 0)
            throw new ArgumentException("必须提供主遥测主题和已确认的非负位点。");
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var connection = SonnetDbJournalConnection.Open(journalPath);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE ReceiptRetention SET AckThrough=$ack
            WHERE Id=1 AND JournalId=$journal AND AckThrough<=$ack
            """;
        command.Parameters.AddWithValue("$ack", offset);
        command.Parameters.AddWithValue("$journal", _compactId);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("主遥测确认水位不能回退或切换账本。");

        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='RuleExecution'";
        if (command.ExecuteScalar() != null)
        {
            // 并发重投若已在压缩前读到回执，也不能在规则凭证删除后再次取得执行权。
            command.CommandText = $"""
                CREATE TRIGGER IF NOT EXISTS ReceiptGuardRules BEFORE INSERT ON RuleExecution
                WHEN NEW.MessageId GLOB '{KeyPrefix}*' AND NOT EXISTS (
                    SELECT 1 FROM ReceiptSource WHERE MessageId=NEW.MessageId AND OriginalIndex=0
                    AND TenantId=NEW.TenantId AND DeviceId=NEW.DeviceId)
                BEGIN SELECT RAISE(ABORT,'inactive receipt source'); END;
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                SELECT BatchId,FirstOffset,LastOffset,PointCount,PayloadSha256,EntrySha256
                FROM ReceiptProof WHERE AckThrough IS NULL AND LastOffset<=$ack ORDER BY LastOffset LIMIT 32
                """;
            var ready = new List<Proof>();
            using (var rows = command.ExecuteReader())
            {
                int budget = 4096;
                while (ready.Count < 32 && rows.Read())
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    int count = rows.GetInt32(3);
                    if (count is < 1 or > SonnetDbPointReceiptBatch.MaxMultiMeasurementPoints)
                        throw new InvalidDataException("压缩凭证点数无效。");
                    if (count > budget)
                        break;
                    budget -= count;
                    ready.Add(new(Guid.Parse(rows.GetString(0)), rows.GetInt64(1), rows.GetInt64(2),
                        count, (byte[])rows[4], (byte[])rows[5]));
                }
            }
            foreach (var proof in ready)
            {
                deadline.Token.ThrowIfCancellationRequested();
                Compact(connection, transaction, proof, offset, deadline.Token);
            }
        }
        deadline.Token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    private sealed record Proof(Guid Id, long First, long Last, int Count, byte[] PayloadHash, byte[] EntryHash);

    /// <summary>持有本机写锁核对完整来源、逐项回执和规则结果，任一凭证缺失时保留原批。</summary>
    private void Compact(SqliteConnection connection, SqliteTransaction transaction, Proof proof, long through,
        CancellationToken token)
    {
        var (entry, batch) = Load(connection, transaction, proof.Id, _recentConfirmation);
        if (entry.Measurement != null || entry.Result.Action != SonnetDbPointReceiptAction.Complete
            || entry.Result.Items.Any(i => i.Status != SonnetDbPointReceiptStatus.Confirmed)
            || batch.Sources.Count != proof.Count || Offset(batch.Sources[0]) != proof.First
            || Offset(batch.Sources[^1]) != proof.Last || proof.Last > through
            || !Convert.FromHexString(batch.PayloadSha256).AsSpan().SequenceEqual(proof.PayloadHash))
            throw new InvalidDataException("压缩凭证与原始回执不一致。");
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", proof.Id.ToString("D"));
        command.CommandText = """
            SELECT s.PointIndex,s.MessageId,s.TenantId,s.DeviceId FROM ReceiptSource s
            JOIN RuleExecution r ON r.TenantId=s.TenantId AND r.DeviceId=s.DeviceId AND r.MessageId=s.MessageId
            WHERE s.BatchId=$id AND s.OriginalIndex=0 AND r.Status='completed' AND r.CompletedAtUnixMs IS NOT NULL
            ORDER BY s.PointIndex LIMIT 641
            """;
        using (var rows = command.ExecuteReader())
        {
            int i = 0;
            for (; i < proof.Count && rows.Read(); i++)
            {
                token.ThrowIfCancellationRequested();
                var source = batch.Sources[i];
                if (rows.GetInt32(0) != i || rows.GetString(1) != source.MessageId
                    || rows.GetString(2) != source.TenantId.ToString("D") || rows.GetString(3) != source.DeviceId.ToString("D")
                    || Offset(source) > through)
                    return;
            }
            if (i != proof.Count || rows.Read())
                return;
        }

        command.CommandText = """
            DELETE FROM RuleExecution WHERE (TenantId,DeviceId,MessageId) IN
            (SELECT TenantId,DeviceId,MessageId FROM ReceiptSource WHERE BatchId=$id AND OriginalIndex=0)
            AND Status='completed' AND CompletedAtUnixMs IS NOT NULL
            """;
        if (command.ExecuteNonQuery() != proof.Count)
            throw new InvalidDataException("规则凭证压缩数量不符。");
        command.CommandText = "DELETE FROM ReceiptSource WHERE BatchId=$id";
        if (command.ExecuteNonQuery() != proof.Count)
            throw new InvalidDataException("回执来源压缩数量不符。");
        command.CommandText = "DELETE FROM ReceiptBatch WHERE BatchId=$id AND EntrySha256=$hash";
        command.Parameters.AddWithValue("$hash", proof.EntryHash);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("原始回执摘要不一致。");
        command.CommandText = "UPDATE ReceiptProof SET AckThrough=$ack WHERE BatchId=$id AND AckThrough IS NULL";
        command.Parameters.AddWithValue("$ack", through);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("无法保存压缩后的确认水位。");
    }

    /// <summary>原始字节只在首次登记写入。回执或来源发生意外损坏时，不能把这批数据当作未提交。</summary>
    private static byte[] Save(SqliteConnection connection, SqliteTransaction transaction, Entry entry,
        SonnetDbPointReceiptBatch? initial)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entry);
        var hash = SHA256.HashData(bytes);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = initial is null
            ? "UPDATE ReceiptBatch SET Entry=$entry, EntrySha256=$sha WHERE BatchId=$id"
            : "INSERT INTO ReceiptBatch(BatchId,Payload,Entry,EntrySha256) VALUES($id,$payload,$entry,$sha)";
        if (initial is not null)
            command.Parameters.AddWithValue("$payload", initial.Payload.ToArray());
        command.Parameters.AddWithValue("$id", entry.BatchId.ToString("D"));
        command.Parameters.AddWithValue("$entry", bytes);
        command.Parameters.AddWithValue("$sha", hash);
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidDataException("未能保存唯一回执批次。");
        return hash;
    }

    /// <summary>仅复用当前登记或最近一次完整确认的解析结果。SQLite 仍是每次读取及合并的依据。</summary>
    private sealed record VerifiedEntry(Entry Entry, SonnetDbPointReceiptBatch Batch, byte[] EntryHash);

    /// <summary>在当前事务中重新计算两份原文的摘要。并发更新导致摘要变化时仍按最新落盘内容重新解析。</summary>
    private static (Entry Entry, SonnetDbPointReceiptBatch Batch) Load(SqliteConnection connection,
        SqliteTransaction? transaction, Guid id, VerifiedEntry? known = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Entry,EntrySha256,Payload FROM ReceiptBatch WHERE BatchId=$id";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read())
            throw new InvalidDataException("消息指向的回执批次缺失。");
        var bytes = (byte[])row[0];
        var hash = SHA256.HashData(bytes);
        if (!hash.AsSpan().SequenceEqual((byte[])row[1]))
            throw new InvalidDataException("回执来源或结果校验失败。");
        var reuse = known != null && known.Entry.BatchId == id && hash.AsSpan().SequenceEqual(known.EntryHash);
        var entry = reuse ? known!.Entry : JsonSerializer.Deserialize<Entry>(bytes);
        if (entry == null || entry.BatchId != id)
            throw new InvalidDataException("回执来源或结果校验失败。");
        var payload = (byte[])row[2];
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(payload)), entry.PayloadSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("回执原始请求校验失败。");
        if (reuse)
            return (entry, known!.Batch);
        var batch = SonnetDbPointReceiptBatch.Prepare(entry.Database, entry.Measurement, id,
            entry.Result.Items.Select(item => item.Source).ToArray(), payload);
        return (entry, batch);
    }
}
