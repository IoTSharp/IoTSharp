using IoTSharp.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IoTSharp.Storage;

/// <summary>保留原始业务来源。OriginalIndex 是分批之前的序号，回执 index 是本批内部序号。</summary>
internal sealed record SonnetDbPointReceiptSource(Guid TenantId, Guid DeviceId, string MessageId, int OriginalIndex);

internal enum SonnetDbPointReceiptStatus { Unknown, Confirmed, Failed }

/// <summary>Complete 表示所有结果已知，仍需逐项处理 Failed。Query 仅允许 GET 对账，Conflict 需要人工核对。</summary>
internal enum SonnetDbPointReceiptAction { Query, Complete, Conflict }

internal sealed record SonnetDbPointReceiptItem(
    SonnetDbPointReceiptSource Source, SonnetDbPointReceiptStatus Status, string? ErrorCode);

internal sealed record SonnetDbPointReceiptResult(
    SonnetDbPointReceiptAction Action, IReadOnlyList<SonnetDbPointReceiptItem> Items);

/// <summary>一份不可变的逐点写请求。调用方需在首次发送前保存批次标识、路径、原文和来源映射。</summary>
internal sealed class SonnetDbPointReceiptBatch
{
    internal const int MaxPoints = 512;
    internal const int MaxMultiMeasurementPoints = 640;
    internal const int MaxPayloadBytes = 1024 * 1024;
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal Guid BatchId { get; }
    internal string Path { get; }
    internal ReadOnlyMemory<byte> Payload { get; }
    internal string PayloadSha256 { get; }
    internal IReadOnlyList<SonnetDbPointReceiptSource> Sources { get; }

    private SonnetDbPointReceiptBatch(string database, string? measurement, Guid batchId,
        SonnetDbPointReceiptSource[] sources, byte[] payload)
    {
        BatchId = batchId;
        Path = measurement is null
            ? $"/v1/db/{Uri.EscapeDataString(database)}/points/receipts/{batchId:D}"
            : $"/v1/db/{Uri.EscapeDataString(database)}/measurements/{Uri.EscapeDataString(measurement)}/json/receipts/{batchId:D}";
        Payload = payload;
        PayloadSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        Sources = Array.AsReadOnly(sources);
    }

    /// <summary>按已校验快照重新复制原文并核对摘要，字节或目标改变即拒绝。来源为不可变记录，无需再次解析每个点。</summary>
    internal SonnetDbPointReceiptBatch? SnapshotForSubmission(string database, string? measurement)
    {
        var snapshot = new SonnetDbPointReceiptBatch(database, measurement, BatchId, Sources.ToArray(), Payload.ToArray());
        return snapshot.Path == Path && snapshot.PayloadSha256 == PayloadSha256 ? snapshot : null;
    }

    /// <summary>校验并快照调用方分配的稳定 UUID、原始 UTF-8 字节和每点来源。重启时按原文恢复，禁止重新序列化。</summary>
    /// <param name="measurement">单表目标。多表协议为 null，每个点的目标和消息身份必须包含在请求原文中。</param>
    internal static SonnetDbPointReceiptBatch Prepare(string database, string? measurement, Guid batchId,
        IReadOnlyList<SonnetDbPointReceiptSource> sources, ReadOnlyMemory<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (measurement is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(measurement);
        ArgumentNullException.ThrowIfNull(sources);
        if (database is "." or ".." || measurement is "." or "..")
            throw new ArgumentException("数据库和测量名称不能使用相对路径。");
        if (batchId == Guid.Empty)
            throw new ArgumentException("必须指定稳定的非空批次 UUID。", nameof(batchId));
        if (sources.Count < 1 || sources.Count > (measurement is null ? MaxMultiMeasurementPoints : MaxPoints))
            throw new ArgumentOutOfRangeException(nameof(sources));
        if (payload.Length is < 1 or > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));

        var bytes = payload.ToArray();
        _ = StrictUtf8.GetCharCount(bytes);
        using var document = JsonDocument.Parse(bytes, JsonOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("precision", out var precision)
            || precision.ValueKind != JsonValueKind.String || precision.GetString() != "ms"
            || !root.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array
            || points.GetArrayLength() != sources.Count)
            throw new ArgumentException("逐点请求必须使用毫秒精度且与来源逐项对应。", nameof(payload));

        var snapshot = new SonnetDbPointReceiptSource[sources.Count];
        var seen = new HashSet<SonnetDbPointReceiptSource>();
        int index = 0;
        foreach (var point in points.EnumerateArray())
        {
            var source = sources[index];
            if (source is null || source.TenantId == Guid.Empty || source.DeviceId == Guid.Empty
                || string.IsNullOrWhiteSpace(source.MessageId) || source.OriginalIndex < 0
                || (index > 0 && source.TenantId != snapshot[0].TenantId) || !seen.Add(source))
                throw new ArgumentException("来源缺失、重复或包含多个租户。", nameof(sources));
            if (point.ValueKind != JsonValueKind.Object || !point.TryGetProperty("t", out var time)
                || time.ValueKind != JsonValueKind.Number || !time.TryGetInt64(out _)
                || !point.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object
                || !point.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object
                || !fields.EnumerateObject().Any())
                throw new ArgumentException($"第 {index} 个测点缺少整数毫秒时间、标签或有效字段。", nameof(payload));
            if (measurement is null && (!point.TryGetProperty("measurement", out var target)
                || target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString())
                || target.GetString()!.Length > 255 || point.TryGetProperty("m", out _)
                || !fields.TryGetProperty("__iotsharp_ingestion_key", out var key)
                || key.ValueKind != JsonValueKind.String || key.GetString() != source.MessageId))
                throw new ArgumentException($"第 {index} 个测点的目标或摄取身份不匹配。", nameof(payload));
            snapshot[index++] = source;
        }
        return new SonnetDbPointReceiptBatch(database, measurement, batchId, snapshot, bytes);
    }

    /// <summary>匹配 POST 或同一路径 GET 的回执。断链传入空状态，未确认结果只能查询，不能据此重发。</summary>
    internal SonnetDbPointReceiptResult Reconcile(HttpStatusCode? status, ReadOnlyMemory<byte> response)
    {
        if (status == HttpStatusCode.Conflict)
            return Unresolved(SonnetDbPointReceiptAction.Conflict);
        if (status != HttpStatusCode.OK || response.IsEmpty)
            return Unresolved();

        try
        {
            using var document = JsonDocument.Parse(response, JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("batchId", out var id)
                || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var uuid)
                || !root.TryGetProperty("payloadSha256", out var sha) || sha.ValueKind != JsonValueKind.String)
                return Unresolved();
            if (uuid != BatchId || !string.Equals(sha.GetString(), PayloadSha256, StringComparison.OrdinalIgnoreCase))
                return Unresolved(SonnetDbPointReceiptAction.Conflict);
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() != Sources.Count)
                return Unresolved();

            var ordered = new SonnetDbPointReceiptItem[Sources.Count];
            var action = SonnetDbPointReceiptAction.Complete;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var position)
                    || position.ValueKind != JsonValueKind.Number || !position.TryGetInt32(out var index)
                    || (uint)index >= (uint)ordered.Length || ordered[index] is not null
                    || !item.TryGetProperty("status", out var value) || value.ValueKind != JsonValueKind.String)
                    return Unresolved();

                string? error = item.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String
                    ? code.GetString() : null;
                var state = value.GetString() switch
                {
                    "confirmed" when code.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null => SonnetDbPointReceiptStatus.Confirmed,
                    "failed" when error is "invalid_point" or "point_rejected" => SonnetDbPointReceiptStatus.Failed,
                    _ => SonnetDbPointReceiptStatus.Unknown
                };
                if (state == SonnetDbPointReceiptStatus.Unknown)
                    action = SonnetDbPointReceiptAction.Query;
                ordered[index] = new SonnetDbPointReceiptItem(Sources[index], state, error);
            }
            return new SonnetDbPointReceiptResult(action, Array.AsReadOnly(ordered));
        }
        catch (JsonException)
        {
            return Unresolved();
        }
        catch (InvalidOperationException)
        {
            // JsonDocument 延迟解码字符串，损坏的 UTF-8 或孤立代理项也无法作为确认依据。
            return Unresolved();
        }
    }

    /// <summary>仅供已保存原始请求的调用方首次提交。返回不确定时只查询一次原目标，重启后直接调用 QueryAsync。</summary>
    internal async Task<SonnetDbPointReceiptResult> SubmitOnceAsync(
        HttpClient client, bool backfill, CancellationToken cancellationToken)
    {
        var result = await PostAsync(client, backfill, cancellationToken).ConfigureAwait(false);
        return result.Action == SonnetDbPointReceiptAction.Query
            ? Merge(result, await QueryAsync(client, cancellationToken).ConfigureAwait(false)) : result;
    }

    /// <summary>只发送一次原始 POST。调用方必须先持久化请求和身份，再决定是否补查。</summary>
    internal Task<SonnetDbPointReceiptResult> PostAsync(
        HttpClient client, bool backfill, CancellationToken cancellationToken)
        => SendAsync(client, HttpMethod.Post, backfill, cancellationToken);

    /// <summary>只用同一来源的新证据补齐未知点。缺失响应不能抹掉已知结果，矛盾证据必须人工核实。</summary>
    internal static SonnetDbPointReceiptResult Merge(SonnetDbPointReceiptResult previous, SonnetDbPointReceiptResult current)
    {
        var conflict = previous with { Action = SonnetDbPointReceiptAction.Conflict };
        if (previous.Action == SonnetDbPointReceiptAction.Conflict || current.Action == SonnetDbPointReceiptAction.Conflict
            || previous.Items.Count != current.Items.Count || previous.Items.Count is < 1 or > MaxMultiMeasurementPoints)
            return conflict;

        var merged = previous.Items.ToArray();
        var action = SonnetDbPointReceiptAction.Complete;
        for (var i = 0; i < merged.Length; i++)
        {
            var next = current.Items[i];
            if (merged[i].Source != next.Source || (merged[i].Status != SonnetDbPointReceiptStatus.Unknown
                && next.Status != SonnetDbPointReceiptStatus.Unknown && merged[i] != next))
                return conflict;
            if (merged[i].Status == SonnetDbPointReceiptStatus.Unknown)
                merged[i] = next;
            if (merged[i].Status == SonnetDbPointReceiptStatus.Unknown)
                action = SonnetDbPointReceiptAction.Query;
        }
        return new(action, Array.AsReadOnly(merged));
    }

    /// <summary>仅按原路径对账。GET 未查到不代表写入失败。</summary>
    internal Task<SonnetDbPointReceiptResult> QueryAsync(HttpClient client, CancellationToken cancellationToken)
        => SendAsync(client, HttpMethod.Get, false, cancellationToken);

    private async Task<SonnetDbPointReceiptResult> SendAsync(HttpClient client, HttpMethod method, bool backfill,
        CancellationToken cancellationToken)
    {
        using var timing = SonnetMqProcessingMetrics.Measure(method == HttpMethod.Post
            ? SonnetMqProcessingMetrics.ReceiptPost : SonnetMqProcessingMetrics.ReceiptQuery);
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(method, Path);
        if (method == HttpMethod.Post)
        {
            request.Headers.Add("X-SonnetDB-Workload", backfill ? "backfill" : "realtime");
            request.Content = new ReadOnlyMemoryContent(Payload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        try
        {
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                return Reconcile(response.StatusCode, default);
            return Reconcile(response.StatusCode, await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return Unresolved();
        }
    }

    /// <summary>无法确认回执属于本批时，保留每条来源并将结果全部置为未知。</summary>
    private SonnetDbPointReceiptResult Unresolved(SonnetDbPointReceiptAction action = SonnetDbPointReceiptAction.Query)
        => new(action, Array.AsReadOnly(Sources.Select(source =>
            new SonnetDbPointReceiptItem(source, SonnetDbPointReceiptStatus.Unknown, null)).ToArray()));
}
