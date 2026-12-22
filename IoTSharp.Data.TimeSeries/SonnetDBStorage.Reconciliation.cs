using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using IoTSharp.Data;
using SonnetDB.Data;

namespace IoTSharp.Storage;

public partial class SonnetDBStorage
{
    /// <summary>找出 SQL 合并时间轴时会折叠的消息。组内顺序必须与主队列一致。</summary>
    internal static Dictionary<(Guid, long), PlayloadData[]> SameMillisecondGroups(IReadOnlyList<PlayloadData> messages)
        => messages.GroupBy(m => (m.DeviceId, ToUnixMilliseconds(m.ts)))
            .Where(g => g.Count() > 1).ToDictionary(g => g.Key, g => g.ToArray());

    /// <summary>仅启动对账使用生产时序库连接。没有逐点读取能力时拒绝确认，禁止降级为只查末值。</summary>
    private async Task<bool> VerifyPhysicalGroupsAsync(IEnumerable<PlayloadData[]> groups, CancellationToken token)
    {
        if (_providerMode != SndbProviderMode.Remote)
            return false;
        var target = ReceiptTarget();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = target.BaseAddress, Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            if (!await VerifyPhysicalGroupAsync(client, target.Database, GetMeasurement(group[0].DeviceId), group, token))
                return false;
        }
        return true;
    }

    /// <summary>原始点按字段分别存储。按相同的消息顺序核对摄取键和每个字段的类型、数量及值，允许稀疏字段。</summary>
    internal static async Task<bool> VerifyPhysicalGroupAsync(HttpClient client, string database, string measurement,
        IReadOnlyList<PlayloadData> group, CancellationToken token)
    {
        if (group.Count is < 2 or > 128 || group.Select(m => m.IngestionKey).Distinct(StringComparer.Ordinal).Count() != group.Count)
            return false;
        var timestamp = ToUnixMilliseconds(group[0].ts);
        var expected = new Dictionary<string, List<(TelemetryData Field, object Raw)>>(StringComparer.Ordinal);
        foreach (var point in group)
        {
            token.ThrowIfCancellationRequested();
            if (point.DeviceId != group[0].DeviceId || ToUnixMilliseconds(point.ts) != timestamp
                || !TryGetVerificationFields(point, out var fields))
                return false;
            foreach (var field in fields)
            {
                if (!expected.TryGetValue(field.KeyName, out var values))
                {
                    if (expected.Count >= 511)
                        return false;
                    expected.Add(field.KeyName, values = []);
                }
                values.Add((field, point.MsgBody[field.KeyName]));
            }
        }

        var path = $"v1/db/{Uri.EscapeDataString(database)}/measurements/{Uri.EscapeDataString(measurement)}/points-at";
        // 全空组也要核对每条摄取键，不能因为没有业务列就跳过物理读取。
        if (expected.Count == 0)
            return await VerifyFieldChunkAsync(client, path, timestamp, group, [IngestionKeyField], expected, token);
        // 同一毫秒也可能命中完整历史块。拆分字段限制解码量，每组都复查全部摄取键。
        foreach (var chunk in System.Linq.Enumerable.Chunk(expected.Keys, 15))
        {
            token.ThrowIfCancellationRequested();
            string[] names = [IngestionKeyField, .. chunk];
            if (!await VerifyFieldChunkAsync(client, path, timestamp, group, names, expected, token))
                return false;
        }
        return true;
    }

    /// <summary>逐字段要求完整序列，不接受响应中额外、缺失或重新排列的值。</summary>
    private static async Task<bool> VerifyFieldChunkAsync(HttpClient client, string path, long timestamp,
        IReadOnlyList<PlayloadData> group, string[] names,
        Dictionary<string, List<(TelemetryData Field, object Raw)>> expected, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(path, new { timestamp, fields = names, limit = group.Count }, token);
        if (response.StatusCode != HttpStatusCode.OK)
            return false;
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = json.RootElement;
        var columns = root.GetProperty("fields");
        if (root.GetProperty("timestamp").GetInt64() != timestamp || columns.GetArrayLength() != names.Length)
            return false;
        int index = 0;
        foreach (var column in columns.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string name = names[index++];
            if (column.GetProperty("name").GetString() != name)
                return false;
            var type = column.GetProperty("type").GetString();
            var values = column.GetProperty("values");
            if (name == IngestionKeyField)
            {
                if (type != "string" || values.GetArrayLength() != group.Count
                    || !values.EnumerateArray().Select(x => x.GetString()).SequenceEqual(group.Select(m => m.IngestionKey)))
                    return false;
                continue;
            }
            var entries = expected[name];
            if (values.GetArrayLength() != entries.Count)
                return false;
            int i = 0;
            foreach (var value in values.EnumerateArray())
            {
                var (field, raw) = entries[i++];
                object? stored = type switch
                {
                    "string" when value.ValueKind == JsonValueKind.String => value.GetString(),
                    "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                    "int64" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var integer) => integer,
                    "float64" when value.ValueKind == JsonValueKind.Number => value.GetDouble(),
                    _ => null
                };
                if (stored is null || !MatchesStoredField(field, raw, stored))
                    return false;
            }
        }
        return true;
    }
}
