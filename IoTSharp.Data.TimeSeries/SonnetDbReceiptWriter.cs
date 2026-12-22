using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace IoTSharp.Storage;

/// <summary>只向规则层交付原始队列的连续成功前缀，保留其余点的回执。</summary>
internal sealed record SonnetDbReceiptWindow(int Confirmed, TelemetryFieldConflictException? Failure,
    IReadOnlyDictionary<Guid, Guid?> Tenants);

/// <summary>此前消息均已完成规则，当前位置没有明确的存储结论，只能查询。</summary>
internal sealed class SonnetDbReceiptPendingException(int confirmed)
    : Exception("遥测写入结果未确认，保留原始队列位点。")
{
    internal int Confirmed { get; } = confirmed;
}

/// <summary>单表按设备分组，多表按租户分组。每个实例只使用一种持久化路径，不自动切换。</summary>
public sealed class SonnetDbReceiptWriter : IDisposable
{
    private readonly HttpClient client;
    private readonly string database;
    private readonly Func<Guid, string> measurement;
    private readonly Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants;
    private readonly int realtimeConcurrency, backfillConcurrency;
    private readonly bool multiMeasurement, compactAcknowledged;
    private readonly SonnetDbReceiptJournal? _journal;
    private readonly SonnetDbRuleLedger? _rules;
    private readonly IDisposable? _journalLease;
    private readonly SonnetDbConsumerInbox? _inbox;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SonnetDbConsumerInbox> _partitions =
        new(StringComparer.Ordinal);
    private readonly AsyncLocal<Delivery?> _delivery = new();

    private SonnetDbConsumerInbox? InboxFor(string topic) =>
        _inbox == null || topic == SonnetDbConsumerInbox.Topic
            ? _inbox : _partitions.GetOrAdd(topic, name => new SonnetDbConsumerInbox(_inbox, name));

    /// <summary>回执写入器为单例。并行分区只共享 HTTP 连接，不共享消费位点或待确认决定。</summary>
    internal sealed class Delivery : IDisposable
    {
        private readonly SonnetDbReceiptWriter _owner;
        internal SonnetDbConsumerInbox Inbox { get; }
        internal string Topic { get; }
        internal long First { get; }
        internal long Last { get; }
        internal bool Combine { get; }
        internal Func<CancellationToken, Task>? Completion { get; set; }

        internal Delivery(SonnetDbReceiptWriter owner, string topic, long first, long last, bool combine)
        {
            if (owner._delivery.Value != null || owner.InboxFor(topic) is not { } inbox)
                throw new InvalidOperationException("原生收件箱交付作用域无效。");
            _owner = owner;
            Inbox = inbox;
            Topic = topic;
            First = first;
            Last = last;
            Combine = combine;
            owner._delivery.Value = this;
        }

        public void Dispose() => _owner._delivery.Value = null;
    }

    private SonnetDbConsumerInbox? CurrentInbox => _delivery.Value?.Inbox ?? _inbox;
    /// <summary>与当前回执目标配套的只读列定义，避免拆批重投时用首条消息猜测既有类型。</summary>
    internal SonnetDBStorage? SchemaSource { get; init; }

    internal bool UsesServerInbox => _inbox != null;

    private SonnetDbReceiptWriter(HttpClient client, string database, Func<Guid, string> measurement,
        Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants,
        int realtimeConcurrency, int backfillConcurrency, bool multiMeasurement)
    {
        this.client = client;
        this.database = database;
        this.measurement = measurement;
        this.tenants = tenants;
        this.realtimeConcurrency = realtimeConcurrency;
        this.backfillConcurrency = backfillConcurrency;
        this.multiMeasurement = multiMeasurement;
    }

    /// <summary>保留原持久卷模式供已有安装独立启动和停写核对。</summary>
    public SonnetDbReceiptWriter(HttpClient client, string database, Func<Guid, string> measurement, string journalPath,
        Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants,
        int realtimeConcurrency, int backfillConcurrency, bool multiMeasurement, bool compactAcknowledged = false)
        : this(client, database, measurement, tenants, realtimeConcurrency, backfillConcurrency, multiMeasurement)
    {
        this.compactAcknowledged = compactAcknowledged;
        _journal = new(journalPath, compactAcknowledged);
        _rules = new(journalPath);
        _journalLease = multiMeasurement ? SonnetDbJournalConnection.Open(journalPath) : null;
    }

    private SonnetDbReceiptWriter(HttpClient client, string database, Func<Guid, string> measurement,
        Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants, SonnetDbConsumerInbox inbox)
        : this(client, database, measurement, tenants, 1, 1, true) => _inbox = inbox;

    /// <summary>单消费组窗口串行登记，避免不同租户竞相修改同一版本。</summary>
    internal static SonnetDbReceiptWriter CreateWithInbox(HttpClient client, string database, Func<Guid, string> measurement,
        Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants, string connectionString,
        SonnetDBStorage? schemaSource = null, bool enableIngest = false)
        => new(client, database, measurement, tenants, new SonnetDbConsumerInbox(connectionString, database, enableIngest))
        { SchemaSource = schemaSource };

    /// <summary>保留已发布的单设备写入构造入口。</summary>
    public SonnetDbReceiptWriter(HttpClient client, string database, Func<Guid, string> measurement, string journalPath,
        Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants, int realtimeConcurrency, int backfillConcurrency)
        : this(client, database, measurement, journalPath, tenants, realtimeConcurrency, backfillConcurrency, false) { }

    /// <summary>使用平台设备关系按批核实租户。写入器拥有传入的 HTTP 客户端，与账本连接一同释放。</summary>
    public SonnetDbReceiptWriter(HttpClient client, string database, Func<Guid, string> measurement, string journalPath,
        IServiceScopeFactory scopes, int realtimeConcurrency, int backfillConcurrency, bool multiMeasurement,
        bool compactAcknowledged = false)
        : this(client, database, measurement, journalPath, (devices, token) => ResolveTenantsAsync(scopes, devices, multiMeasurement, token),
            realtimeConcurrency, backfillConcurrency, multiMeasurement, compactAcknowledged) { }

    /// <summary>沿用遥测存储的目标库、设备表命名和访问令牌。禁用重定向，避免改投其他目标。</summary>
    internal static SonnetDbReceiptWriter Create(SonnetDBStorage storage, IServiceScopeFactory scopes,
        string? path, int realtime, int backfill, bool multiMeasurement = false, bool compactAcknowledged = false,
        string? inboxConnection = null, bool enableIngest = false)
    {
        var (address, db, token) = storage.ReceiptTarget();
        var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 256 * 1024
        };
        try
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (inboxConnection != null)
                return CreateWithInbox(http, db, storage.GetMeasurement,
                    (devices, ct) => ResolveTenantsAsync(scopes, devices, true, ct), inboxConnection, storage, enableIngest);
            return new(http, db, storage.GetMeasurement, path!, scopes, realtime, backfill, multiMeasurement, compactAcknowledged)
            { SchemaSource = storage };
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>按交付批次重新读取平台设备关系。多设备模式一页覆盖完整回执，不跨批缓存归属。</summary>
    private static async Task<Dictionary<Guid, Guid?>> ResolveTenantsAsync(IServiceScopeFactory scopes,
        Guid[] devices, bool activeOnly, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var result = new Dictionary<Guid, Guid?>(devices.Length);
        int pageSize = activeOnly ? SonnetDbPointReceiptBatch.MaxMultiMeasurementPoints : 256;
        foreach (var ids in devices.Chunk(pageSize))
        {
            var query = context.Device.AsNoTracking().Where(d => ids.Contains(d.Id));
            if (activeOnly)
                query = query.Where(d => !d.Deleted);
            var page = await query
                .Select(d => new { d.Id, d.TenantId }).ToListAsync(cancellationToken);
            foreach (var row in page)
                result.Add(row.Id, row.TenantId);
        }
        return result;
    }

    /// <summary>
    /// 仅在首次写入之前重试只读的租户核验。短时 SQL 准入过载最多尝试六次，十秒后不再发起重试，
    /// 单次查询仍受调用方和整批写入期限约束。不得重试登记、POST 或规则。
    /// </summary>
    private async Task<Dictionary<Guid, Guid?>> ReadTenantsAsync(Guid[] devices, CancellationToken token)
    {
        const int maxAttempts = 6;
        var limit = TimeSpan.FromSeconds(10);
        var started = Stopwatch.GetTimestamp();
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptTenant);
                return await tenants(devices, token);
            }
            catch (Exception ex) when (attempt + 1 < maxAttempts && !token.IsCancellationRequested
                && SonnetDbWriteRecovery.IsTransientDatabaseError(ex))
            {
                var delay = TimeSpan.FromMilliseconds(100 << attempt);
                if (Stopwatch.GetElapsedTime(started) + delay >= limit)
                    throw;
                await Task.Delay(delay, token);
                if (Stopwatch.GetElapsedTime(started) >= limit)
                    throw;
            }
        }
        throw new InvalidOperationException("没有取得设备租户核验结果。");
    }

    /// <summary>同一设备内不跨批追写未知点。明确失败只按原消息下标返回，其他设备已写的后缀留待重新拉取。</summary>
    internal async Task<SonnetDbReceiptWindow> WriteAsync(IReadOnlyList<PlayloadData> messages, bool backfill,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        if (messages.Count is < 1 or > 16384 || messages.Any(m => m.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(m.IngestionKey))
            || messages.DistinctBy(m => m.IngestionKey, StringComparer.Ordinal).Count() != messages.Count)
            throw new InvalidDataException("遥测批次过大或原始消息身份无效。");

        if (multiMeasurement && messages.Any(m => !m.HasExplicitTimestamp))
            throw new InvalidDataException("多设备回执需要消息中的原始时间，不能用当前时间替代。");
        var replayKeys = multiMeasurement && messages.Any(m => m.IsRecoveryReplay)
            ? messages.Where(m => m.IsRecoveryReplay).Select(m => m.IngestionKey).ToHashSet(StringComparer.Ordinal)
            : null;
        var devices = messages.Select(m => m.DeviceId).Distinct().ToArray();
        var owners = await ReadTenantsAsync(devices, token);
        if (devices.Any(id => owners.GetValueOrDefault(id).GetValueOrDefault() == Guid.Empty))
            throw new InvalidDataException("无法核对遥测设备的租户，已停止写入。");
        var targets = devices.ToDictionary(id => id, measurement);
        if (multiMeasurement && (targets.Values.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 255)
            || targets.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != devices.Length))
            throw new InvalidDataException("设备的遥测表名无效或重叠，已停止写入。");
        var groups = Enumerable.Range(0, messages.Count).GroupBy(index =>
            multiMeasurement ? owners[messages[index].DeviceId]!.Value : messages[index].DeviceId);

        var confirmed = new bool[messages.Count];
        var failures = new TelemetryFieldConflictException?[messages.Count];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(backfill ? backfillConcurrency : realtimeConcurrency, 1, 16),
            CancellationToken = token
        };
        await Parallel.ForEachAsync(groups, options, async (group, stop) =>
        {
            var indices = group.ToArray();
            var table = multiMeasurement ? null : targets[group.Key];
            var tenant = multiMeasurement ? group.Key : owners[group.Key]!.Value;
            var data = indices.Select(index => messages[index]).ToArray();
            IReadOnlyList<SonnetDbPointReceiptBatch> Encode(PlayloadData[] input)
            {
                using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptEncode);
                return table is null
                    ? SonnetDbReceiptEncoder.EncodeMulti(database, id => targets[id], tenant, input, SchemaSource)
                    : SonnetDbReceiptEncoder.Encode(database, table, tenant, input, SchemaSource);
            }
            IReadOnlyList<SonnetDbPointReceiptBatch> batches;
            try
            {
                batches = Encode(data);
            }
            catch (TelemetryFieldConflictException ex)
            {
                // 编码器还没有提交任何点，先单独处理该组的有效前缀。
                var index = indices[ex.MessageIndex];
                failures[index] = new(index, messages[index].DeviceId, ex.FieldName, ex.Reason);
                if (ex.MessageIndex == 0)
                    return;
                batches = Encode(data[..ex.MessageIndex]);
            }

            var position = 0;
            foreach (var batch in batches)
            {
                stop.ThrowIfCancellationRequested();
                var reply = CurrentInbox is { } inbox
                    ? await inbox.WriteAsync(client, database, table, batch, backfill, stop, replayKeys)
                    : await _journal!.WriteAsync(client, database, table, batch, backfill, stop, replayKeys);
                if (reply.Action == SonnetDbPointReceiptAction.Conflict)
                    throw new InvalidDataException("原始消息、写入目标或回执身份冲突，需人工对账。");
                int succeeded = 0, rejected = 0;
                foreach (var item in reply.Items)
                {
                    var index = indices[position++];
                    if (item.Status == SonnetDbPointReceiptStatus.Failed)
                    {
                        rejected++;
                        failures[index] = new(index, messages[index].DeviceId, "fields", item.ErrorCode!);
                    }
                    confirmed[index] = item.Status == SonnetDbPointReceiptStatus.Confirmed;
                    if (confirmed[index])
                        succeeded++;
                }
                SonnetMqProcessingMetrics.RecordReceiptPoints("confirmed", succeeded);
                SonnetMqProcessingMetrics.RecordReceiptPoints("failed", rejected);
                SonnetMqProcessingMetrics.RecordReceiptPoints("unknown", reply.Items.Count - succeeded - rejected);
                if (succeeded != reply.Items.Count)
                    break;
            }
        });
        var first = Array.IndexOf(confirmed, false);
        return first < 0 ? new(messages.Count, null, owners) : new(first, failures[first], owners);
    }

    /// <summary>用不含重投标记的原始消息内容核验规则凭证。没有规则也记录本次已完成的决定。</summary>
    internal Task RunRulesOnceAsync(SonnetDbReceiptWindow window, PlayloadData message, Func<Task> run, CancellationToken token)
        => CurrentInbox is { } inbox
            ? inbox.ExecuteOnceAsync(window.Tenants[message.DeviceId]!.Value, message.DeviceId, message.IngestionKey,
                Fingerprint(message), run, token)
            : _rules!.ExecuteOnceAsync(window.Tenants[message.DeviceId]!.Value, message.DeviceId, message.IngestionKey,
                Fingerprint(message), run, token);

    /// <summary>无规则决定写入当前收件箱，必须等待持久化成功才能确认。</summary>
    internal async Task RecordNoRulesAsync(SonnetDbReceiptWindow window, IReadOnlyList<PlayloadData> messages, CancellationToken token)
    {
        if (CurrentInbox is not { } inbox)
        {
            RecordNoRules(window, messages, token);
            return;
        }
        using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptNoRules);
        var decisions = messages.Select(m =>
            (window.Tenants[m.DeviceId]!.Value, m.DeviceId, m.IngestionKey, Fingerprint(m))).ToArray();
        // 仅当整批都无业务动作时，交给调用方在成功退出派发后确认。混合批和失败前缀仍立即落决定。
        if (_delivery.Value is { Combine: true, Completion: null } delivery && window.Failure == null
            && window.Confirmed == messages.Count
            && inbox.PrepareCompletion(delivery.Topic, delivery.First, delivery.Last, decisions) is { } complete)
        {
            delivery.Completion = complete;
            return;
        }
        await inbox.RecordNoRulesAsync(decisions, token);
    }

    /// <summary>同一事务记录已核实无规则的消息，保留后续重投需要的内容校验。</summary>
    internal void RecordNoRules(SonnetDbReceiptWindow window, IReadOnlyList<PlayloadData> messages, CancellationToken token)
    {
        using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.ReceiptNoRules);
        _rules!.RecordNoRules(messages.Select(m =>
            (window.Tenants[m.DeviceId]!.Value, m.DeviceId, m.IngestionKey, Fingerprint(m))).ToArray(), token,
            compactAcknowledged ? Environment.GetEnvironmentVariable("IOTSHARP_NO_RULE_REVIEW") : null);
    }

    private static string Fingerprint(PlayloadData message)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message)));

    /// <summary>仅在主队列确认响应与预期位点一致后调用，传入已完成的末位点。</summary>
    internal void AcknowledgeThrough(string topic, long offset, CancellationToken token)
        => _journal!.AcknowledgeThrough(topic, offset, token);

    /// <summary>拉取之前用原消费组对账，补记服务端已接受的 ACK。</summary>
    internal Task ReconcileConsumerAsync(string topic, string consumerGroup, long? nextOffset, CancellationToken token)
        => InboxFor(topic)?.ReconcileConsumerAsync(topic, consumerGroup, nextOffset, token) ?? Task.CompletedTask;

    /// <summary>队列确认前检查持久化完成证明。</summary>
    internal Task VerifyAcknowledgementAsync(string topic, long offset, CancellationToken token)
        => InboxFor(topic)?.VerifyAcknowledgementAsync(topic, offset, token) ?? Task.CompletedTask;

    /// <summary>确认后按相同位点压缩已完成的整批记录。</summary>
    internal Task AcknowledgeThroughAsync(string topic, long offset, CancellationToken token)
    {
        if (InboxFor(topic) is { } inbox)
            return inbox.AcknowledgeThroughAsync(topic, offset, token);
        AcknowledgeThrough(topic, offset, token);
        return Task.CompletedTask;
    }

    /// <summary>退出时释放专用客户端和保持账本打开的连接。</summary>
    public void Dispose()
    {
        client.Dispose();
        _inbox?.Dispose();
        _journalLease?.Dispose();
    }
}
