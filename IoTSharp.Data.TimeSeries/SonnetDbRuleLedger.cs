using Microsoft.Data.Sqlite;

namespace IoTSharp.Storage;

/// <summary>
/// 每条已落库消息的整组规则共享一份凭证。只有明确完成的同一消息可以跳过执行。
/// 规则可能调用外部服务，started 状态不能靠超时自动解除，必须核对业务副作用。
/// </summary>
internal sealed class SonnetDbRuleLedger
{
    private readonly string _journalPath;

    /// <summary>在逐点回执所在的本机持久化文件内初始化规则凭证表。</summary>
    internal SonnetDbRuleLedger(string journalPath)
    {
        _journalPath = journalPath;
        using var connection = SonnetDbJournalConnection.Open(journalPath);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS RuleExecution (
                TenantId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                MessageId TEXT NOT NULL,
                Fingerprint TEXT NOT NULL,
                Status TEXT NOT NULL CHECK (Status IN ('started','completed')),
                StartedAtUnixMs INTEGER NOT NULL,
                CompletedAtUnixMs INTEGER,
                CHECK ((Status = 'completed') = (CompletedAtUnixMs IS NOT NULL)),
                PRIMARY KEY (TenantId, DeviceId, MessageId)
            ) WITHOUT ROWID;
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// 将本次已确认无规则绑定的消息在一个事务内记为完成，不为每条消息单独同步日志。
    /// 未决动作默认拒绝。仅当本次完整批次无需派发且有逐条人工处置凭据时允许留痕核销。
    /// </summary>
    /// <param name="messages">已确认写入且无需派发的消息身份和原始内容摘要。</param>
    /// <param name="cancellationToken">取消时保留队列位点，重投可重新核对已提交凭证。</param>
    /// <param name="review">运维审批号及批次、请求摘要、原始开始时间和指纹。只用于队首原消息。</param>
    internal void RecordNoRules(IReadOnlyList<(Guid TenantId, Guid DeviceId, string MessageId, string Fingerprint)> messages,
        CancellationToken cancellationToken, string? review = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(messages));
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var connection = SonnetDbJournalConnection.Open(_journalPath);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // 人工处置、旧版 SQLite 和非标准身份仍使用原逐条路径。冲突必须逐条检验，不能以忽略插入代替核对。
        if (messages.Count is >= 16 and <= SonnetDbPointReceiptBatch.MaxMultiMeasurementPoints
            && string.IsNullOrEmpty(review) && SonnetDbJournalConnection.SupportsJsonEach(command)
            && TryInsertCompleted(command, messages, now, deadline.Token))
        {
            deadline.Token.ThrowIfCancellationRequested();
            transaction.Commit();
            return;
        }
        command.Parameters.Clear();
        var tenant = command.Parameters.Add("$tenant", SqliteType.Text);
        var device = command.Parameters.Add("$device", SqliteType.Text);
        var message = command.Parameters.Add("$message", SqliteType.Text);
        var fingerprint = command.Parameters.Add("$fingerprint", SqliteType.Text);
        command.Parameters.AddWithValue("$time", now);
        const string insert = """
            INSERT INTO RuleExecution (TenantId, DeviceId, MessageId, Fingerprint, Status, StartedAtUnixMs, CompletedAtUnixMs)
            VALUES ($tenant, $device, $message, $fingerprint, 'completed', $time, $time)
            ON CONFLICT (TenantId, DeviceId, MessageId) DO NOTHING;
            """;
        command.CommandText = insert;
        foreach (var item in messages)
        {
            deadline.Token.ThrowIfCancellationRequested();
            ValidateIdentity(item);
            tenant.Value = item.TenantId.ToString("D");
            device.Value = item.DeviceId.ToString("D");
            message.Value = item.MessageId;
            fingerprint.Value = item.Fingerprint;
            if (command.ExecuteNonQuery() != 1)
            {
                if (item == messages[0] && !string.IsNullOrEmpty(review))
                    ReviewPendingRule(command, review, messages.Count);
                CheckCompleted(command, item.Fingerprint);
                command.CommandText = insert;
            }
        }
        deadline.Token.ThrowIfCancellationRequested();
        transaction.Commit();
    }


    /// <summary>仅为全新、已确认无规则的批次批量登记。碰到旧凭证后在同一事务逐项核实，任何冲突均整体回滚。</summary>
    private static bool TryInsertCompleted(SqliteCommand command,
        IReadOnlyList<(Guid TenantId, Guid DeviceId, string MessageId, string Fingerprint)> messages,
        long now, CancellationToken token)
    {
        foreach (var item in messages)
        {
            token.ThrowIfCancellationRequested();
            ValidateIdentity(item);
            if (item.MessageId.Length > 256 || item.Fingerprint.Length > 128
                || item.MessageId.Contains('\0') || item.Fingerprint.Contains('\0'))
                return false;
        }
        command.CommandText = """
            INSERT INTO RuleExecution (TenantId,DeviceId,MessageId,Fingerprint,Status,StartedAtUnixMs,CompletedAtUnixMs)
            SELECT json_extract(value,'$.TenantId'), json_extract(value,'$.DeviceId'),
                   json_extract(value,'$.MessageId'), json_extract(value,'$.Fingerprint'), 'completed', $time, $time
            FROM json_each($rows) WHERE true
            ON CONFLICT (TenantId,DeviceId,MessageId) DO NOTHING
            """;
        command.Parameters.AddWithValue("$time", now);
        command.Parameters.AddWithValue("$rows", System.Text.Json.JsonSerializer.Serialize(
            messages.Select(m => new { m.TenantId, m.DeviceId, m.MessageId, m.Fingerprint })));
        token.ThrowIfCancellationRequested();
        return command.ExecuteNonQuery() == messages.Count;
    }

    private static void ValidateIdentity((Guid TenantId, Guid DeviceId, string MessageId, string Fingerprint) item)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(item.TenantId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(item.DeviceId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.MessageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Fingerprint);
    }

    /// <summary>
    /// 仅在无规则批次的同一事务内处理经人工接受的历史不确定性。保留独立处置记录，
    /// 不把它当作历史外部动作成功的证明。回执压缩不会移除该记录。
    /// </summary>
    private static void ReviewPendingRule(SqliteCommand owner, string review, int count)
    {
        var parts = review.Split(':', 5);
        if (parts.Length != 5 || !Guid.TryParseExact(parts[0], "D", out var decision) || decision == Guid.Empty
            || !Guid.TryParseExact(parts[1], "D", out var batch) || batch == Guid.Empty
            || parts[2].Length != 64 || !parts[2].All(char.IsAsciiHexDigit)
            || !long.TryParse(parts[3], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var started) || started <= 0
            || parts[4].Length != 64 || !parts[4].All(char.IsAsciiHexDigit)
            || !string.Equals(parts[4], (string?)owner.Parameters["$fingerprint"].Value, StringComparison.Ordinal))
            return;

        using var cmd = owner.Connection!.CreateCommand();
        cmd.Transaction = owner.Transaction;
        cmd.Parameters.AddWithValue("$decision", decision.ToString("D"));
        cmd.Parameters.AddWithValue("$batch", batch.ToString("D"));
        cmd.Parameters.AddWithValue("$digest", Convert.FromHexString(parts[2]));
        cmd.Parameters.AddWithValue("$started", started);
        cmd.Parameters.AddWithValue("$count", count);
        foreach (var name in new[] { "$tenant", "$device", "$message", "$fingerprint", "$time" })
            cmd.Parameters.AddWithValue(name, owner.Parameters[name].Value);
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RuleExecutionReview(
                DecisionId TEXT PRIMARY KEY, BatchId TEXT NOT NULL, PayloadSha256 BLOB NOT NULL,
                TenantId TEXT NOT NULL, DeviceId TEXT NOT NULL, MessageId TEXT NOT NULL, Fingerprint TEXT NOT NULL,
                StartedAtUnixMs INTEGER NOT NULL, ReviewedAtUnixMs INTEGER NOT NULL, Disposition TEXT NOT NULL
            ) WITHOUT ROWID;
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO RuleExecutionReview
            SELECT $decision,p.BatchId,p.PayloadSha256,r.TenantId,r.DeviceId,r.MessageId,r.Fingerprint,
                   r.StartedAtUnixMs,$time,'historical_effect_unknown_current_no_rules'
            FROM ReceiptProof p JOIN ReceiptBatch b ON b.BatchId=p.BatchId AND b.EntrySha256=p.EntrySha256
            JOIN ReceiptSource s ON s.BatchId=p.BatchId AND s.PointIndex=0 AND s.OriginalIndex=0
            JOIN RuleExecution r ON s.MessageId=r.MessageId AND s.DeviceId=r.DeviceId AND s.TenantId=r.TenantId
            JOIN ReceiptRetention a ON a.Id=1 AND a.AckThrough=p.FirstOffset-1
            WHERE p.BatchId=$batch AND p.PayloadSha256=$digest AND p.AckThrough IS NULL
              AND p.PointCount=$count AND p.LastOffset=p.FirstOffset+$count-1
              AND s.MessageId='sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:' || p.FirstOffset
              AND r.MessageId=$message AND r.TenantId=$tenant AND r.DeviceId=$device AND r.Fingerprint=$fingerprint
              AND r.StartedAtUnixMs=$started AND r.Status='started' AND r.CompletedAtUnixMs IS NULL
            """;
        if (cmd.ExecuteNonQuery() != 1)
            return;
        cmd.CommandText = """
            UPDATE RuleExecution SET Status='completed',CompletedAtUnixMs=$time
            WHERE TenantId=$tenant AND DeviceId=$device AND MessageId=$message AND Fingerprint=$fingerprint
              AND StartedAtUnixMs=$started AND Status='started' AND CompletedAtUnixMs IS NULL
            """;
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("人工处置未能匹配原始规则凭证，已取消整批处理。");
    }

    /// <summary>
    /// 对租户与设备下的稳定原消息 ID 抢占执行权，再调用整组规则。
    /// 指纹不符或已有未决凭证时拒绝重放。规则失败、取消或完成凭证写入失败时向上层报告异常。
    /// </summary>
    /// <param name="tenantId">来源租户。</param>
    /// <param name="deviceId">来源设备。</param>
    /// <param name="messageId">跨重投与恢复主题保持不变的消息身份。</param>
    /// <param name="fingerprint">原消息内容的稳定摘要，与当前分批方式无关。</param>
    /// <param name="run">按业务顺序执行该消息的全部规则。</param>
    /// <param name="cancellationToken">取消新执行。已成功的规则即使此时收到取消也会记录完成。</param>
    internal async Task ExecuteOnceAsync(Guid tenantId, Guid deviceId, string messageId, string fingerprint,
        Func<Task> run, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfEqual(tenantId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(deviceId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        ArgumentNullException.ThrowIfNull(run);

        using var connection = SonnetDbJournalConnection.Open(_journalPath);
        using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$tenant", tenantId.ToString("D"));
        command.Parameters.AddWithValue("$device", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$message", messageId);
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        var time = command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.CommandText = """
            INSERT INTO RuleExecution (TenantId, DeviceId, MessageId, Fingerprint, Status, StartedAtUnixMs)
            VALUES ($tenant, $device, $message, $fingerprint, 'started', $time)
            ON CONFLICT (TenantId, DeviceId, MessageId) DO NOTHING;
            """;
        cancellationToken.ThrowIfCancellationRequested();
        // 单条 INSERT 独立提交，调用规则时不持有 SQLite 写事务，也不能因规则异常而回滚凭证。
        if (command.ExecuteNonQuery() != 1)
        {
            CheckCompleted(command, fingerprint);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await run().ConfigureAwait(false);

        time.Value = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        command.CommandText = """
            UPDATE RuleExecution SET Status = 'completed', CompletedAtUnixMs = $time
            WHERE TenantId = $tenant AND DeviceId = $device AND MessageId = $message
              AND Fingerprint = $fingerprint AND Status = 'started';
            """;
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("规则已经执行，但未能确认原始执行凭证，需人工对账。");
    }

    /// <summary>仅接受内容一致、状态及完成时间均有效的凭证，其他状态均保留消息等待核对。</summary>
    private static void CheckCompleted(SqliteCommand command, string fingerprint)
    {
        command.CommandText = """
            SELECT Fingerprint, Status, CompletedAtUnixMs FROM RuleExecution
            WHERE TenantId = $tenant AND DeviceId = $device AND MessageId = $message;
            """;
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("无法核实原始规则执行凭证，需人工对账。");
        if (!string.Equals(reader.GetString(0), fingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException("相同消息身份的规则内容指纹冲突，需人工对账。");
        if (reader.GetString(1) != "completed" || reader.IsDBNull(2))
            throw new InvalidOperationException("规则正在执行或结果未知，禁止自动重放。");
    }
}
