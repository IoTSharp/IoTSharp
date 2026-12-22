using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using SonnetDB.Data;

namespace IoTSharp.Storage;

/// <summary>
/// 将遥测回执映射到 SonnetMQ 的原生收件箱协议。应用不持有消费状态，不能自行建组、启用或重置水位。
/// </summary>
internal sealed class SonnetDbConsumerInbox : IDisposable
{
    internal const string Topic = "iotsharp.services.datastream.telemetrydata";
    private const string Prefix = "sonnetmq:telemetry:" + Topic + ":";
    private readonly string _database;
    private readonly HttpClient _mq;
    private readonly string _path;
    private string? _group;

    private sealed record Source(long Offset, string Identity);
    private sealed record Batch(Guid BatchId, byte[] Payload, Source[] Sources, byte[] Results);
    private sealed record Reply(long NextOffset, bool Acquired, Batch[] Batches, string? ReceiptDatabase);
    private sealed record Decision(long Offset, string Fingerprint, string Status, Guid ClaimId);
    private sealed record Target(string Endpoint, string Database, bool Backfill, Guid Tenant, Guid Device);

    /// <summary>连接实际的消息库。遥测库只用于核对原请求的写入目标，两个库可以处于不同实例。</summary>
    internal SonnetDbConsumerInbox(string connectionString, string database)
    {
        var builder = new SndbConnectionStringBuilder(connectionString);
        var db = builder.ResolveDatabase();
        if (builder.ResolveMode() != SndbProviderMode.Remote || string.IsNullOrWhiteSpace(db)
            || string.IsNullOrWhiteSpace(builder.Token) || !string.IsNullOrWhiteSpace(builder.Username))
            throw new InvalidOperationException("原生收件箱需要带 Bearer 凭据的远程 SonnetMQ 连接。");
        _database = database;
        _path = $"/v1/db/{Uri.EscapeDataString(db)}/mq/{Topic}/inbox";
        _mq = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = new Uri(builder.ResolveBaseUrl()), Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 20 * 1024 * 1024
        };
        _mq.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
    }

    private async Task<Reply> CallAsync(string action, CancellationToken token, long offset = 0,
        Guid batchId = default, byte[]? payload = null, Source[]? sources = null, byte[]? results = null,
        Decision[]? decisions = null)
    {
        if (_group == null)
            throw new InvalidOperationException("原消费组尚未核实。");
        using var response = await _mq.PostAsJsonAsync(_path, new
        {
            consumerGroup = _group, action, offset, batchId, payload = payload ?? [], sources = sources ?? [],
            results = results ?? [], decisions = decisions ?? []
        }, token);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
            throw new InvalidOperationException($"SonnetMQ 拒绝收件箱操作 {action}，禁止跳过未决消息。");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<Reply>(token)
            ?? throw new InvalidDataException("SonnetMQ 收件箱响应为空。");
        if (reply.ReceiptDatabase != _database || reply.NextOffset < 0 || reply.Batches is null)
            throw new InvalidDataException("原消费组没有绑定预期的逐点回执库。");
        return reply;
    }

    /// <summary>服务端按队列自身的控制记录恢复，订阅只检查返回位点。</summary>
    internal async Task ReconcileConsumerAsync(string topic, string consumerGroup, long? nextOffset, CancellationToken token)
    {
        if (topic != Topic || string.IsNullOrWhiteSpace(consumerGroup) || nextOffset is null or < 0
            || _group != null && _group != consumerGroup)
            throw new InvalidDataException("主队列或原消费组位点缺失。");
        _group = consumerGroup;
        if ((await CallAsync("read", token)).NextOffset != nextOffset)
            throw new InvalidDataException("原消费组位点与收件箱不一致。");
    }

    private static long Offset(string id)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)
            || !long.TryParse(id.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || id != Prefix + offset.ToString(CultureInfo.InvariantCulture) || offset == long.MaxValue)
            throw new InvalidDataException("主队列消息身份无效。");
        return offset;
    }

    /// <summary>按服务端已登记的原始请求恢复，跨批次重拉时逐项核对来源和实际点值。未知项只查询原 UUID。</summary>
    internal async Task<SonnetDbPointReceiptResult> WriteAsync(HttpClient client, string database, string? measurement,
        SonnetDbPointReceiptBatch batch, bool backfill, CancellationToken token, IReadOnlySet<string>? replayKeys = null)
    {
        if (database != _database || measurement != null || batch.SnapshotForSubmission(database, null) is not { } input
            || client.BaseAddress is not { Scheme: "http" or "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 } address)
            throw new InvalidDataException("原生收件箱只接受原始多表目标。");
        var endpoint = address.AbsoluteUri.TrimEnd('/');
        var active = await CallAsync("read", token);
        var output = input.Reconcile(null, default).Items.ToArray();
        var positions = input.Sources.Select((s, i) => (s, i)).ToDictionary(pair => Offset(pair.s.MessageId), pair => pair.i);
        if (input.Sources.Any(s => s.OriginalIndex != 0) || positions.Keys.Min() < active.NextOffset)
            throw new InvalidDataException("拒绝已确认的消息或非原始来源。");
        using var incoming = active.Batches.Length == 0 ? null : JsonDocument.Parse(input.Payload);
        var fresh = new HashSet<int>(Enumerable.Range(0, output.Length));
        foreach (var prior in active.Batches)
        {
            token.ThrowIfCancellationRequested();
            if (!prior.Sources.Any(s => positions.ContainsKey(s.Offset)))
                continue;
            var sources = prior.Sources.Select(s =>
            {
                var owner = JsonSerializer.Deserialize<Target>(s.Identity) ?? throw new InvalidDataException("原始目标缺失。");
                if (owner.Endpoint != endpoint || owner.Database != database || owner.Backfill != backfill)
                    throw new InvalidDataException("原始写入目标发生变化。");
                return new SonnetDbPointReceiptSource(owner.Tenant, owner.Device, Prefix + s.Offset.ToString(CultureInfo.InvariantCulture), 0);
            }).ToArray();
            var saved = SonnetDbPointReceiptBatch.Prepare(database, null, prior.BatchId, sources, prior.Payload);
            using var original = JsonDocument.Parse(prior.Payload);
            var matches = new List<(int Original, int Current)>();
            for (int i = 0; i < sources.Length; i++)
            {
                if (!positions.TryGetValue(prior.Sources[i].Offset, out int current))
                    continue;
                if (!fresh.Remove(current) || input.Sources[current] != sources[i]
                    || original.RootElement.GetProperty("points")[i].GetRawText() !=
                        incoming!.RootElement.GetProperty("points")[current].GetRawText())
                    throw new InvalidDataException("重投的消息身份或目标值不一致。");
                matches.Add((i, current));
            }
            var known = new SonnetDbPointReceiptResult(SonnetDbPointReceiptAction.Complete,
                sources.Select((s, i) => prior.Results[i] switch
                {
                    0 => new SonnetDbPointReceiptItem(s, SonnetDbPointReceiptStatus.Unknown, null),
                    1 => new(s, SonnetDbPointReceiptStatus.Confirmed, null),
                    2 => new(s, SonnetDbPointReceiptStatus.Failed, "invalid_point"),
                    3 => new(s, SonnetDbPointReceiptStatus.Failed, "point_rejected"),
                    _ => throw new InvalidDataException("原批次存在未解决的回执冲突。")
                }).ToArray());
            if (matches.Any(m => prior.Results[m.Original] == 0))
            {
                known = SonnetDbPointReceiptBatch.Merge(known, await saved.QueryAsync(client, token));
                await ReportAsync(saved.BatchId, known, token);
            }
            foreach (var (oldIndex, newIndex) in matches)
                output[newIndex] = known.Items[oldIndex];
        }

        if (fresh.Any(i => replayKeys?.Contains(input.Sources[i].MessageId) == true))
            throw new InvalidDataException("重投消息没有原始提交凭据。");
        var stop = Array.FindIndex(output, x => x.Status != SonnetDbPointReceiptStatus.Confirmed
            && !fresh.Contains(positions[Offset(x.Source.MessageId)]));
        var remaining = fresh.Where(i => stop < 0 || i < stop).Order().ToArray();
        if (remaining.Length > 0)
        {
            var request = remaining.Length == output.Length ? input : SonnetDbPointReceiptBatch.Prepare(
                database, null, Guid.NewGuid(), remaining.Select(i => input.Sources[i]).ToArray(),
                Encoding.UTF8.GetBytes("{\"precision\":\"ms\",\"points\":[" +
                    string.Join(",", remaining.Select(i => incoming!.RootElement.GetProperty("points")[i].GetRawText())) + "]}"));
            var origins = request.Sources.Select(s => new Source(Offset(s.MessageId),
                JsonSerializer.Serialize(new Target(endpoint, database, backfill, s.TenantId, s.DeviceId)))).ToArray();
            var registration = await CallAsync("register", token, batchId: request.BatchId, payload: request.Payload.ToArray(), sources: origins);
            if (!registration.Acquired)
                throw new InvalidOperationException("没有取得首次提交权。");
            var posted = await request.SubmitOnceAsync(client, backfill, token);
            await ReportAsync(request.BatchId, posted, token);
            for (int i = 0; i < remaining.Length; i++)
                output[remaining[i]] = posted.Items[i];
        }
        return new(output.Any(x => x.Status == SonnetDbPointReceiptStatus.Unknown)
            ? SonnetDbPointReceiptAction.Query : SonnetDbPointReceiptAction.Complete, output);
    }

    private async Task ReportAsync(Guid id, SonnetDbPointReceiptResult reply, CancellationToken token)
    {
        var results = reply.Items.Select(item => (byte)(reply.Action == SonnetDbPointReceiptAction.Conflict ? 4 : item switch
        {
            { Status: SonnetDbPointReceiptStatus.Confirmed } => 1,
            { Status: SonnetDbPointReceiptStatus.Failed, ErrorCode: "invalid_point" } => 2,
            { Status: SonnetDbPointReceiptStatus.Failed, ErrorCode: "point_rejected" } => 3,
            _ => 0
        })).ToArray();
        await CallAsync("result", token, batchId: id, results: results);
        if (reply.Action == SonnetDbPointReceiptAction.Conflict)
            throw new InvalidDataException("原批次回执冲突。");
    }

    private static Decision Rule(Guid tenant, Guid device, string id, string fingerprint, string status, Guid claim)
        => new(Offset(id), $"{tenant:N}/{device:N}/{fingerprint}", status, claim);

    /// <summary>平台给出明确的无适用规则决定，消费组执行权由服务端判定。</summary>
    internal async Task RecordNoRulesAsync(IReadOnlyList<(Guid TenantId, Guid DeviceId, string MessageId, string Fingerprint)> messages,
        CancellationToken token)
    {
        if (messages.Count != 0)
            await CallAsync("decide", token, decisions: messages.Select(m =>
                Rule(m.TenantId, m.DeviceId, m.MessageId, m.Fingerprint, "skipped", Guid.Empty)).ToArray());
    }

    /// <summary>仅在服务端持久化本次认领并明确授予执行权后调用业务处理器。</summary>
    internal async Task ExecuteOnceAsync(Guid tenantId, Guid deviceId, string messageId, string fingerprint,
        Func<Task> run, CancellationToken token)
    {
        var start = Rule(tenantId, deviceId, messageId, fingerprint, "started", Guid.NewGuid());
        if (!(await CallAsync("decide", token, decisions: [start])).Acquired)
            return;
        token.ThrowIfCancellationRequested();
        await run();
        await CallAsync("decide", token, decisions: [start with { Status = "completed" }]);
    }

    internal async Task VerifyAcknowledgementAsync(string topic, long offset, CancellationToken token)
    {
        if (topic != Topic)
            throw new InvalidDataException("主题不匹配。");
        await CallAsync("verify", token, offset);
    }

    /// <summary>由服务端一次校验和确认，响应未知时仅回读同组。不会回退到公开 ACK 入口。</summary>
    internal async Task AcknowledgeThroughAsync(string topic, long offset, CancellationToken token)
    {
        if (topic != Topic)
            throw new InvalidDataException("主题不匹配。");
        Reply reply;
        try
        {
            reply = await CallAsync("ack", token, offset);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
        {
            reply = await CallAsync("read", token);
        }
        if (reply.NextOffset != checked(offset + 1))
            throw new InvalidDataException("SonnetMQ 可靠消费确认未能核实。");
    }

    public void Dispose() => _mq.Dispose();
}
