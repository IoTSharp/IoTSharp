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
