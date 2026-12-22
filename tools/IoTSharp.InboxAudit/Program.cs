using System.Data.Common;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using IoTSharp.EventBus.SonnetMQ;

// 仅读取原生收件箱、原逐点回执和实际物理字段。运行中不写本地凭证，不调用任何确认或修复接口。
const string Key = "__iotsharp_ingestion_key";
var stage = "arguments";
if (args.Length != 1 || !int.TryParse(args[0], out int limit) || limit is < 1 or > 640)
    return 2;
if (!SonnetMqPartitionLayout.TryReadAudit(Environment.GetEnvironmentVariable, out var layout))
{
    Console.Error.WriteLine("audit-not-verified stage=partition");
    return 2;
}
var topic = layout.TelemetryTopic;
Console.WriteLine($"topic={topic} dataPartitions={layout.Count} partitionIndex={layout.Index}");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
var ct = deadline.Token;
var strict = new JsonDocumentOptions { AllowDuplicateProperties = false };
try
{
    stage = "connection";
    using var mq = Connect("EventBusMQ", out var mqDatabase);
    using var db = Connect("TelemetryStorage", out var database);
    async Task<JsonElement> ReadAsync(HttpClient client, string path, object? body)
    {
        using var response = body == null ? await client.GetAsync(path, ct) : await client.PostAsJsonAsync(path, body, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct), strict);
        return json.RootElement.Clone();
    }

    var path = $"/v1/db/{mqDatabase}/mq/{topic}/inbox";
    var command = new { consumerGroup = "iotsharp", action = "read" };
    stage = "sample";
    JsonElement batch = default;
    long through = -1;
    for (int attempt = 0; attempt < 16; attempt++)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = await ReadAsync(mq, path, command);
        Require(snapshot.GetProperty("receiptDatabase").GetString() == database);
        var batches = snapshot.GetProperty("batches");
        if (batches.GetArrayLength() > 0)
        {
            batch = batches[0];
            through = batch.GetProperty("sources").EnumerateArray().Max(s => s.GetProperty("offset").GetInt64());
            break;
        }
        await Task.Delay(125 + attempt * 15, ct);
    }
    Require(through >= 0);
    var payload = batch.GetProperty("payload").GetBytesFromBase64();
    var id = batch.GetProperty("batchId").GetGuid();
    using var data = JsonDocument.Parse(payload, strict);
    var points = data.RootElement.GetProperty("points").EnumerateArray().ToArray();
    var sources = batch.GetProperty("sources");
    Require(points.Length is > 0 and <= 640 && points.Length == sources.GetArrayLength());
    var identities = new HashSet<long>();
    for (int i = 0; i < points.Length; i++)
    {
        long offset = sources[i].GetProperty("offset").GetInt64();
        Require(offset >= 0 && identities.Add(offset) && points[i].GetProperty("fields").GetProperty(Key).GetString() ==
            FormattableString.Invariant($"sonnetmq:telemetry:{topic}:{offset}"));
        if (layout.Count > 1)
        {
            using var target = JsonDocument.Parse(sources[i].GetProperty("identity").GetString()!, strict);
            Require(layout.MatchesDevice(target.RootElement.GetProperty("Device").GetGuid()));
        }
    }

    // 只选已实际越过末位点的批次，避免采到刚登记而还未落库的请求。
    stage = "consumer-progress";
    long next = -1;
    for (int i = 0; i < 10 && next <= through; i++)
    {
        await Task.Delay(250 + i * 100, ct);
        var state = await ReadAsync(mq, path, command);
        Require(state.GetProperty("receiptDatabase").GetString() == database);
        next = state.GetProperty("nextOffset").GetInt64();
    }
    Require(next > through);
    stage = "receipt";
    var receipt = await ReadAsync(db, $"/v1/db/{database}/points/receipts/{id:D}", null);
    var items = receipt.GetProperty("items");
    Require(receipt.GetProperty("batchId").GetGuid() == id
        && Convert.ToHexStringLower(SHA256.HashData(payload)) == receipt.GetProperty("payloadSha256").GetString()?.ToLowerInvariant()
        && items.GetArrayLength() == points.Length);
    var seen = new HashSet<int>();
    foreach (var item in items.EnumerateArray())
    {
        int index = item.GetProperty("index").GetInt32();
        Require(index >= 0 && index < points.Length && seen.Add(index) && item.GetProperty("status").GetString() == "confirmed"
            && (!item.TryGetProperty("errorCode", out var error) || error.ValueKind == JsonValueKind.Null));
    }
    Console.WriteLine($"batch={id:D} confirmed={points.Length} digest=matched through={through} next={next}");
    int inspected = 0, fieldsChecked = 0, groupCount = 0;
    foreach (var group in points.GroupBy(p => (Table: p.GetProperty("measurement").GetString()!, Time: p.GetProperty("t").GetInt64())).Take(limit))
    {
        ct.ThrowIfCancellationRequested();
        var rows = group.Select(p => p.GetProperty("fields")).ToArray();
        Require(group.Key.Table.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && rows.Length <= 128);
        var fields = rows.SelectMany(row => row.EnumerateObject().Select(f => f.Name)).Distinct(StringComparer.Ordinal).ToArray();
        Require(fields.Length is >= 1 and <= 512 && fields.Contains(Key, StringComparer.Ordinal));
        stage = "points-at";
        var actual = await ReadAsync(db, $"/v1/db/{database}/measurements/{group.Key.Table}/points-at",
            new { timestamp = group.Key.Time, fields, limit = 128 });
        var columns = actual.GetProperty("fields");
        Require(actual.GetProperty("timestamp").GetInt64() == group.Key.Time && columns.GetArrayLength() == fields.Length);
        stage = "values";
        for (int j = 0; j < fields.Length; j++)
        {
            var column = columns[j];
            var name = fields[j];
            var values = column.GetProperty("values");
            var expected = rows.Where(row => row.TryGetProperty(name, out _)).Select(row => row.GetProperty(name)).ToArray();
            Require(column.GetProperty("name").GetString() == name && values.GetArrayLength() == expected.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                Require(Matches(expected[i], values[i], column.GetProperty("type").GetString()));
                fieldsChecked++;
            }
        }
        inspected += rows.Length;
        if (++groupCount % 64 == 0)
            Console.WriteLine($"verifiedGroups={groupCount} points={inspected}");
        await Task.Delay(15, ct);
    }
    Console.WriteLine($"matched={inspected} fieldsIncludingKeys={fieldsChecked} groups={groupCount}");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"audit-not-verified stage={stage} type={error.GetType().Name}");
    return 1;
}

/// <summary>使用应用原连接，只允许明确指定的远程库。禁止传递重定向或输出凭据。</summary>
static HttpClient Connect(string name, out string database)
{
    var builder = new DbConnectionStringBuilder
    {
        ConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__" + name) ?? throw new InvalidDataException()
    };
    var source = builder["Data Source"].ToString()!;
    Require(source.StartsWith("sonnetdb+", StringComparison.Ordinal));
    var url = new Uri(source["sonnetdb+".Length..]);
    database = url.AbsolutePath.Trim('/');
    Require(url.Scheme is "http" or "https" && url.UserInfo.Length + url.Query.Length + url.Fragment.Length == 0
        && database.Length > 0 && database.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));
    var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    {
        BaseAddress = url, Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 20 * 1024 * 1024
    };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder["Token"].ToString());
    return client;
}

static bool Matches(JsonElement expected, JsonElement actual, string? type)
    => actual.ValueKind == expected.ValueKind && type switch
    {
        "string" => expected.GetString() == actual.GetString(),
        "boolean" => expected.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "int64" => expected.TryGetInt64(out var value) && actual.GetInt64() == value,
        "float64" => !expected.TryGetInt64(out _) && double.IsFinite(actual.GetDouble()) && expected.GetDouble() == actual.GetDouble(),
        _ => false
    };

static void Require(bool valid)
{
    if (!valid)
        throw new InvalidDataException();
}
