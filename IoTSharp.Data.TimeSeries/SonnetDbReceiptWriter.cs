using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace IoTSharp.Storage;

/// <summary>只向规则层交付原始队列的连续成功前缀。其余点的回执保留在本机账本中。</summary>
internal sealed record SonnetDbReceiptWindow(int Confirmed, TelemetryFieldConflictException? Failure,
    IReadOnlyDictionary<Guid, Guid?> Tenants);

/// <summary>此前消息均已完成规则，当前位置没有明确的存储结论，只能查询。</summary>
internal sealed class SonnetDbReceiptPendingException(int confirmed)
    : Exception("遥测写入结果未确认，保留原始队列位点。")
{
    internal int Confirmed { get; } = confirmed;
}

/// <summary>按设备顺序写入，每个订阅独立限制并发。服务端回执与规则凭证共享本机持久库。</summary>
public sealed class SonnetDbReceiptWriter(
    HttpClient client, string database, Func<Guid, string> measurement, string journalPath,
    Func<Guid[], CancellationToken, Task<Dictionary<Guid, Guid?>>> tenants,
    int realtimeConcurrency, int backfillConcurrency) : IDisposable
{
    private readonly SonnetDbReceiptJournal _journal = new(journalPath);
    private readonly SonnetDbRuleLedger _rules = new(journalPath);

    /// <summary>沿用遥测存储的目标库、设备表命名和访问令牌。禁用重定向，避免改投其他目标。</summary>
    internal static SonnetDbReceiptWriter Create(SonnetDBStorage storage, IServiceScopeFactory scopes,
        string path, int realtime, int backfill)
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
            return new(http, db, storage.GetMeasurement, path, ResolveTenantsAsync, realtime, backfill);
        }
        catch
        {
            http.Dispose();
            throw;
        }

        // 租户只从平台设备关系读取，消息字段不能指定归属。
        async Task<Dictionary<Guid, Guid?>> ResolveTenantsAsync(Guid[] devices, CancellationToken cancellationToken)
        {
            await using var scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var result = new Dictionary<Guid, Guid?>();
            foreach (var ids in devices.Chunk(256))
            {
                var page = await context.Device.AsNoTracking().Where(d => ids.Contains(d.Id))
                    .Select(d => new { d.Id, d.TenantId }).ToListAsync(cancellationToken);
                foreach (var row in page)
                    result.Add(row.Id, row.TenantId);
            }
            return result;
        }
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

        var groups = Enumerable.Range(0, messages.Count).GroupBy(index => messages[index].DeviceId).ToArray();
        var owners = await tenants(groups.Select(g => g.Key).ToArray(), token);
        if (groups.Any(g => owners.GetValueOrDefault(g.Key).GetValueOrDefault() == Guid.Empty))
            throw new InvalidDataException("无法核对遥测设备的租户，已停止写入。");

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
            var device = group.Key;
            var table = measurement(device);
            var tenant = owners[device]!.Value;
            var data = indices.Select(index => messages[index]).ToArray();
            IReadOnlyList<SonnetDbPointReceiptBatch> batches;
            try
            {
                batches = SonnetDbReceiptEncoder.Encode(database, table, tenant, data);
            }
            catch (TelemetryFieldConflictException ex)
            {
                // 编码器还没有提交任何点，先单独处理同设备的有效前缀。
                var index = indices[ex.MessageIndex];
                failures[index] = new(index, device, ex.FieldName, ex.Reason);
                if (ex.MessageIndex == 0)
                    return;
                batches = SonnetDbReceiptEncoder.Encode(database, table, tenant, data[..ex.MessageIndex]);
            }

            var position = 0;
            foreach (var batch in batches)
            {
                stop.ThrowIfCancellationRequested();
                var reply = await _journal.WriteAsync(client, database, table, batch, backfill, stop);
                if (reply.Action == SonnetDbPointReceiptAction.Conflict)
                    throw new InvalidDataException("原始消息、写入目标或回执身份冲突，需人工对账。");
                foreach (var item in reply.Items)
                {
                    var index = indices[position++];
                    if (item.Status == SonnetDbPointReceiptStatus.Failed)
                        failures[index] = new(index, device, "fields", item.ErrorCode!);
                    confirmed[index] = item.Status == SonnetDbPointReceiptStatus.Confirmed;
                }
                if (reply.Items.Any(item => item.Status != SonnetDbPointReceiptStatus.Confirmed))
                    break;
            }
        });
        var first = Array.IndexOf(confirmed, false);
        return first < 0 ? new(messages.Count, null, owners) : new(first, failures[first], owners);
    }

    /// <summary>用不含重投标记的原始消息内容核验规则凭证。没有规则也记录本次已完成的决定。</summary>
    internal Task RunRulesOnceAsync(SonnetDbReceiptWindow window, PlayloadData message, Func<Task> run, CancellationToken token)
        => _rules.ExecuteOnceAsync(window.Tenants[message.DeviceId]!.Value, message.DeviceId, message.IngestionKey,
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message))), run, token);

    public void Dispose() => client.Dispose();
}
