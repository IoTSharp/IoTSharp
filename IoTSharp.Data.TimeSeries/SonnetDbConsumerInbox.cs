using IoTSharp.Data;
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
    private readonly string _topic;
    private readonly string _prefix;
    private readonly bool _ownsClient;
    private bool _supportsDecideAck;
    private readonly bool _enableIngest;
    private bool _supportsIngest;
    internal bool UsesNativeIngest => _enableIngest && _supportsIngest;
    private long _emptyAt = -1;
    private readonly string _database;
    private readonly HttpClient _mq;
    private readonly string _path;
    private string? _group;

    private sealed record Source(long Offset, string Identity);
    private sealed record Batch(Guid BatchId, byte[] Payload, Source[] Sources, byte[] Results);
    private sealed record Reply(long NextOffset, bool Acquired, Batch[] Batches, string? ReceiptDatabase,
        bool SupportsDecideAck = false, bool? HasPendingBatches = null, bool SupportsIngest = false);
    private sealed record Decision(long Offset, string Fingerprint, string Status, Guid ClaimId);
    private sealed record Target(string Endpoint, string Database, bool Backfill, Guid Tenant, Guid Device);

    /// <summary>连接实际的消息库。遥测库只用于核对原请求的写入目标，两个库可以处于不同实例。</summary>
    internal SonnetDbConsumerInbox(string connectionString, string database, bool enableIngest = false)
    {
        var builder = new SndbConnectionStringBuilder(connectionString);
        var db = builder.ResolveDatabase();
        if (builder.ResolveMode() != SndbProviderMode.Remote || string.IsNullOrWhiteSpace(db)
            || string.IsNullOrWhiteSpace(builder.Token) || !string.IsNullOrWhiteSpace(builder.Username))
            throw new InvalidOperationException("原生收件箱需要带 Bearer 凭据的远程 SonnetMQ 连接。");
        _database = database;
        _topic = Topic;
        _prefix = "sonnetmq:telemetry:" + Topic + ":";
        _ownsClient = true;
        _enableIngest = enableIngest;
        _path = $"/v1/db/{Uri.EscapeDataString(db)}/mq/{Topic}/inbox";
        _mq = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            BaseAddress = new Uri(builder.ResolveBaseUrl()), Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 20 * 1024 * 1024
        };
        _mq.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
    }

    /// <summary>分区共享同一连接池，各自保留组位点、回执能力和消息身份前缀。</summary>
    internal SonnetDbConsumerInbox(SonnetDbConsumerInbox parent, string topic)
    {
        if (parent._topic != Topic || !topic.StartsWith(Topic + ".p", StringComparison.Ordinal)
            || topic.Length != Topic.Length + 7 || topic[^3] != '.'
            || !int.TryParse(topic.AsSpan(Topic.Length + 2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            || count is not (2 or 4 or 8)
            || !int.TryParse(topic.AsSpan(topic.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index >= count)
            throw new ArgumentException("无效的遥测分区主题。", nameof(topic));
        _mq = parent._mq;
        _database = parent._database;
        _enableIngest = parent._enableIngest;
        _topic = topic;
        _prefix = "sonnetmq:telemetry:" + topic + ":";
        _path = parent._path.Replace("/mq/" + Topic + "/", "/mq/" + topic + "/", StringComparison.Ordinal);
    }

    private async Task<Reply> CallAsync(string action, CancellationToken token, long offset = 0,
        Guid batchId = default, byte[]? payload = null, Source[]? sources = null, byte[]? results = null,
        Decision[]? decisions = null)
    {
        if (_group == null)
            throw new InvalidOperationException("原消费组尚未核实。");
        using var timing = SonnetMqProcessingMetrics.MeasureInbox(action);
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
        if (topic != _topic || string.IsNullOrWhiteSpace(consumerGroup) || nextOffset is null or < 0
            || _group != null && _group != consumerGroup)
            throw new InvalidDataException("主队列或原消费组位点缺失。");
        _group = consumerGroup;
        _emptyAt = -1;
        var snapshot = await CallAsync("read", token);
        if (snapshot.NextOffset != nextOffset)
            throw new InvalidDataException("原消费组位点与收件箱不一致。");
        _supportsDecideAck = snapshot.SupportsDecideAck;
        _supportsIngest = snapshot.SupportsIngest;
        if (snapshot.HasPendingBatches == false && snapshot.Batches.Length == 0)
            _emptyAt = snapshot.NextOffset;
    }

    private long Offset(string id)
    {
        if (!id.StartsWith(_prefix, StringComparison.Ordinal)
            || !long.TryParse(id.AsSpan(_prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || id != _prefix + offset.ToString(CultureInfo.InvariantCulture) || offset == long.MaxValue)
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
        // 只有服务端明确证明没有保留后缀且位点正好相同，才省去一次读取。
        // 在登记前消费这份证明，失败、重投、第二个租户或拆批均重新读取原窗口。
        var emptyAt = Interlocked.Exchange(ref _emptyAt, -1);
        var active = emptyAt >= 0 && Offset(input.Sources[0].MessageId) == emptyAt
            ? new Reply(emptyAt, false, [], _database)
            : await CallAsync("read", token);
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
                return new SonnetDbPointReceiptSource(owner.Tenant, owner.Device, _prefix + s.Offset.ToString(CultureInfo.InvariantCulture), 0);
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
            SonnetDbPointReceiptResult posted;
            if (UsesNativeIngest && _mq.BaseAddress!.AbsoluteUri.TrimEnd('/') == endpoint)
            {
                posted = await IngestAsync(client, request, origins, active.NextOffset, backfill, token);
            }
            else
            {
                var registration = await CallAsync("register", token, batchId: request.BatchId, payload: request.Payload.ToArray(), sources: origins);
                if (!registration.Acquired)
                    throw new InvalidOperationException("没有取得首次提交权。");
                posted = await request.SubmitOnceAsync(client, backfill, token);
                await ReportAsync(request.BatchId, posted, token);
            }
            for (int i = 0; i < remaining.Length; i++)
                output[remaining[i]] = posted.Items[i];
        }
        return new(output.Any(x => x.Status == SonnetDbPointReceiptStatus.Unknown)
            ? SonnetDbPointReceiptAction.Query : SonnetDbPointReceiptAction.Complete, output);
    }

    /// <summary>每次尝试使用相同 UUID、原始字节和来源。只承认服务端在登记前明确返回的两种限流。</summary>
    private async Task<(SonnetDbPointReceiptResult Result, int RetryAfterMs)> TryIngestAsync(
        SonnetDbPointReceiptBatch batch, Source[] sources, bool backfill, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _path)
        {
            Content = JsonContent.Create(new
            {
                consumerGroup = _group, action = "ingest", receiptDatabase = _database,
                batchId = batch.BatchId, payload = batch.Payload, sources
            })
        };
        request.Headers.Add("X-SonnetDB-Workload", backfill ? "backfill" : "realtime");
        try
        {
            using var timing = SonnetMqProcessingMetrics.MeasureInbox("ingest");
            using var response = await _mq.SendAsync(request, token);
            var body = await response.Content.ReadAsByteArrayAsync(token);
            if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests && body.Length is > 0 and <= 4096)
            {
                using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    && error.GetString() is "receipt_busy" or "backfill_rate_limited")
                    return (batch.Reconcile(null, default), error.GetString() == "receipt_busy" ? 250 : 1000);
            }
            return (batch.Reconcile(response.StatusCode, body), 0);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            return (batch.Reconcile(null, default), 0);
        }
    }

    /// <summary>已登记的批次只查原 UUID。限流且明确尚未登记时才能有界退避，断链绝不重投。</summary>
    private async Task<SonnetDbPointReceiptResult> IngestAsync(HttpClient client, SonnetDbPointReceiptBatch batch,
        Source[] sources, long expectedNext, bool backfill, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var stop = deadline.Token;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            var (reply, delay) = await TryIngestAsync(batch, sources, backfill, stop);
            if (reply.Action == SonnetDbPointReceiptAction.Conflict)
                throw new InvalidDataException("联合摄取身份或逐点回执冲突。");
            if (reply.Action != SonnetDbPointReceiptAction.Query)
                return reply;
            var snapshot = await CallAsync("read", stop);
            if (snapshot.NextOffset != expectedNext)
                throw new InvalidDataException("联合摄取对账时原组位点已变化。");
            var original = snapshot.Batches.SingleOrDefault(b => b.BatchId == batch.BatchId);
            if (original != null)
            {
                if (!original.Sources.SequenceEqual(sources) || !original.Payload.AsSpan().SequenceEqual(batch.Payload.Span))
                    throw new InvalidDataException("联合摄取原始来源或请求不匹配。");
                var result = SonnetDbPointReceiptBatch.Merge(reply, await batch.QueryAsync(client, stop));
                await ReportAsync(batch.BatchId, result, stop);
                return result;
            }
            if (delay == 0 || attempt == 3 || snapshot.HasPendingBatches == true && snapshot.Batches.Length == 0)
                break;
            var positions = sources.Select(s => s.Offset).ToHashSet();
            if (snapshot.Batches.Any(b => b.Sources.Any(s => positions.Contains(s.Offset))))
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(delay << attempt), stop);
        }
        throw new InvalidDataException("联合摄取未能核实原登记，保留未决位点。");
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

    private Decision Rule(Guid tenant, Guid device, string id, string fingerprint, string status, Guid claim)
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
        if (topic != _topic)
            throw new InvalidDataException("主题不匹配。");
        await CallAsync("verify", token, offset);
    }

    /// <summary>由服务端一次校验和确认，响应未知时仅回读同组。不会回退到公开 ACK 入口。</summary>
    internal async Task AcknowledgeThroughAsync(string topic, long offset, CancellationToken token)
        => await CompleteAsync(topic, offset, null, token);

    /// <summary>仅完整、连续的无规则交付可合并决定与 ACK。调用方必须在派发成功后才执行返回的操作。</summary>
    internal Func<CancellationToken, Task>? PrepareCompletion(string topic, long first, long last,
        IReadOnlyList<(Guid TenantId, Guid DeviceId, string MessageId, string Fingerprint)> messages)
    {
        if (!_supportsDecideAck || topic != _topic || first < 0 || last < first || last == long.MaxValue
            || messages.Count == 0 || last - first != messages.Count - 1)
            return null;
        var decisions = new Decision[messages.Count];
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            var decision = Rule(m.TenantId, m.DeviceId, m.MessageId, m.Fingerprint, "skipped", Guid.Empty);
            if (decision.Offset != first + i)
                return null;
            decisions[i] = decision;
        }
        return token => CompleteAsync(topic, last, decisions, token);
    }

    private async Task CompleteAsync(string topic, long offset, Decision[]? decisions, CancellationToken token)
    {
        if (topic != _topic)
            throw new InvalidDataException("主题不匹配。");
        Reply reply;
        try
        {
            reply = await CallAsync(decisions == null ? "ack" : "decide_ack", token, offset, decisions: decisions);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            reply = await CallAsync("read", token);
        }
        if (reply.NextOffset != checked(offset + 1))
            throw new InvalidDataException("SonnetMQ 可靠消费确认未能核实。");
        if (reply.HasPendingBatches == false && reply.Batches.Length == 0)
            _emptyAt = reply.NextOffset;
    }

    public void Dispose()
    {
        if (_ownsClient)
            _mq.Dispose();
    }
}
