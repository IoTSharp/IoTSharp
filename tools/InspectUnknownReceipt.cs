#:property TargetFramework=net10.0
#:property PublishAot=false
#:property ManagePackageVersionsCentrally=false
#:package Microsoft.Data.Sqlite@10.0.16
#:package SonnetDB@5.3.0

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SonnetDB.Data;

// 只允许读取原回执和实际可见点。即使全匹配也不证明 WAL 持久性，不变更回执、规则凭证或消费位点。
const string Key = "__iotsharp_ingestion_key";
const string Prefix = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:";
var strict = new JsonDocumentOptions { AllowDuplicateProperties = false };
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
var token = deadline.Token;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; deadline.Cancel(); };
int requests = 0;
bool confirmedProof = false;
var stage = "arguments";
try
{
    if (args.Length == 1 && args[0] == "--self-test")
        return SelfTest();
    if (args.Length is < 4 or > 12 || !File.Exists(args[0])
        || !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out long first)
        || !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int count)
        || count is < 1 or > 640 || first < 0 || first > long.MaxValue - count)
    {
        Console.Error.WriteLine("InspectUnknownReceipt <ledger> <batch-uuid|auto> <firstOffset> <count> [--confirmed-proof] [--ledger-only] [--settings file] [--export newPayloadFile] [--take n]");
        return 2;
    }
    bool ledgerOnly = false;
    string? settings = null, export = null;
    int take = count;
    for (int i = 4; i < args.Length; i++)
    {
        token.ThrowIfCancellationRequested();
        switch (args[i])
        {
            case "--ledger-only": ledgerOnly = true; break;
            case "--confirmed-proof": confirmedProof = true; break;
            case "--settings": settings = args[++i]; break;
            case "--export": export = args[++i]; break;
            case "--take": take = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
            default: return 2;
        }
    }
    if (take < 1 || take > count || (confirmedProof && (args[1] == "auto" || export != null)))
        return 2;

    stage = "ledger";
    var original = ReadLedger(args[0], args[1], first, count, confirmedProof);
    Console.WriteLine($"ledger=verified batch={original.Id:D} first={first} count={count} through={original.Through} unknown={original.Unknown} rulesStarted={original.Started} rulesCompleted={original.Completed} digest={Convert.ToHexString(SHA256.HashData(original.Payload))}");
    if (confirmedProof)
        Console.WriteLine($"pendingProof=verified rulesAbsent={count - original.Started - original.Completed} ruleFingerprints=notCompared ackAllowed=false");
    if (export != null)
    {
        stage = "export";
        Export(original.Payload, export);
        Console.WriteLine($"exportedBytes={original.Payload.Length}");
    }
    if (ledgerOnly)
        return 0;

    stage = "target";
    using var client = OpenClient(original, settings);
    if (confirmedProof)
    {
        stage = "receipt";
        var path = $"/v1/db/{Uri.EscapeDataString(original.Database)}/points/receipts/{original.Id:D}";
        using var response = await client.GetAsync(path, token);
        Require(response.StatusCode == HttpStatusCode.OK);
        using var receipt = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token), strict);
        VerifyReceipt(receipt.RootElement, original.Id, Convert.ToHexString(SHA256.HashData(original.Payload)), count);
        Console.WriteLine($"serverReceipt=verified confirmed={count}");
    }
    stage = "query";
    var observations = new Observation[count];
    var groups = original.Points.GroupBy(p => (p.Measurement, p.Timestamp)).Where(g => g.First().Index < take).ToArray();
    int processed = 0;
    foreach (var group in groups)
    {
        token.ThrowIfCancellationRequested();
        var points = group.ToArray();
        await InspectAsync(client, original.Database, points, observations);
        if (++processed % 32 == 0 || processed == groups.Length)
            Console.Error.WriteLine($"groups={processed}/{groups.Length} requests={requests}");
        if (processed < groups.Length)
            await Task.Delay(15, token);
    }
    stage = "summary";
    int prefix = observations.Take(take).TakeWhile(x => x.Status == "MATCH").Count();
    int seenPrefix = observations.Take(take).TakeWhile(x => x.Hits == 1).Count();
    Console.WriteLine($"inspected={take} matchedPrefix={prefix} uniqueKeyPrefix={seenPrefix} laterMatches={observations.Take(take).Skip(prefix).Count(x => x.Status == "MATCH")} requests={requests}");
    foreach (var category in observations.Take(take).GroupBy(x => (x.Status, x.Hits)))
        Console.WriteLine($"status={category.Key.Status} hits={category.Key.Hits} count={category.Count()}");
    for (int start = 0, end; start < take; start = end)
    {
        token.ThrowIfCancellationRequested();
        var sample = observations[start];
        end = start + 1;
        for (; end < take && observations[end] == sample; end++)
            token.ThrowIfCancellationRequested();
        Console.WriteLine($"offsets={first + start}..{first + end - 1} status={sample.Status} hits={sample.Hits}");
    }
    return prefix == take ? 0 : 4;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine($"stage={stage} status=cancelled");
    return 5;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"stage={stage} status=unverified error={ex.GetType().Name}");
    return 3;
}

/// <summary>在一份只读 SQLite 快照内逐项核对原文、条目、来源索引和记录目标，拒绝跨批、缺项或重排。</summary>
Batch ReadLedger(string path, string requested, long first, int count, bool confirmedProof)
{
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 5
    }.ToString());
    db.Open();
    using var txn = db.BeginTransaction(deferred: true);
    using var cmd = db.CreateCommand();
    cmd.Transaction = txn;
    cmd.CommandText = """
        SELECT b.BatchId,b.Payload,b.Entry,b.EntrySha256,r.Endpoint,r.DatabaseName,r.Backfill,r.AckThrough
        FROM ReceiptSource s JOIN ReceiptBatch b ON b.BatchId=s.BatchId CROSS JOIN ReceiptRetention r
        WHERE s.MessageId=$key AND s.OriginalIndex=0 AND s.PointIndex=0 AND r.Id=1
          AND length(b.Payload) BETWEEN 1 AND 1048576 AND length(b.Entry) BETWEEN 1 AND 4194304
        LIMIT 2
        """;
    cmd.Parameters.AddWithValue("$key", Prefix + first.ToString(CultureInfo.InvariantCulture));
    string database, endpoint;
    Guid id;
    byte[] payload;
    long through;
    var sources = new (string Message, Guid Tenant, Guid Device)[count];
    var points = new Point[count];
    int unknown = 0;
    using (var row = cmd.ExecuteReader())
    {
        Require(row.Read());
        id = Guid.ParseExact(row.GetString(0), "D");
        Require(id != Guid.Empty && (requested == "auto" || id == Guid.Parse(requested)));
        payload = (byte[])row[1];
        var bytes = (byte[])row[2];
        Require(SHA256.HashData(bytes).AsSpan().SequenceEqual((byte[])row[3]));
        endpoint = row.GetString(4);
        database = row.GetString(5);
        through = row.GetInt64(7);
        using var entry = JsonDocument.Parse(bytes, strict);
        var e = entry.RootElement;
        Require(e.GetProperty("BatchId").GetGuid() == id && e.GetProperty("Measurement").ValueKind == JsonValueKind.Null
            && e.GetProperty("Endpoint").GetString() == endpoint && e.GetProperty("Database").GetString() == database
            && e.GetProperty("Backfill").GetBoolean() == row.GetBoolean(6)
            && Convert.ToHexString(SHA256.HashData(payload)).Equals(e.GetProperty("PayloadSha256").GetString(), StringComparison.OrdinalIgnoreCase));
        var result = e.GetProperty("Result");
        var items = result.GetProperty("Items");
        using var body = JsonDocument.Parse(payload, strict);
        var array = body.RootElement.GetProperty("points");
        Require(body.RootElement.GetProperty("precision").GetString() == "ms" && items.GetArrayLength() == count
            && array.GetArrayLength() == count && result.GetProperty("Action").GetInt32() == (confirmedProof ? 1 : 0));
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            var source = item.GetProperty("Source");
            string message = Prefix + (first + i).ToString(CultureInfo.InvariantCulture);
            Guid device = source.GetProperty("DeviceId").GetGuid(), tenant = source.GetProperty("TenantId").GetGuid();
            Require(device != Guid.Empty && tenant != Guid.Empty && (i == 0 || sources[0].Tenant == tenant)
                && source.GetProperty("OriginalIndex").GetInt32() == 0 && source.GetProperty("MessageId").GetString() == message);
            int status = item.GetProperty("Status").GetInt32();
            if (confirmedProof)
                Require(status == 1 && (!item.TryGetProperty("ErrorCode", out var error) || error.ValueKind == JsonValueKind.Null));
            if (status == 0)
                unknown++;
            sources[i] = (message, tenant, device);
            var p = array[i];
            string name = p.GetProperty("measurement").GetString()!;
            long ts = p.GetProperty("t").GetInt64();
            var fields = p.GetProperty("fields");
            Require(name.EndsWith($"_{device:N}", StringComparison.Ordinal) && name.Length <= 255
                && ts >= 0 && ts < long.MaxValue && !p.GetProperty("tags").EnumerateObject().Any()
                && fields.GetProperty(Key).GetString() == message && fields.EnumerateObject().Take(513).Count() is >= 2 and <= 512);
            points[i] = new(i, device, name, ts, message, fields.Clone());
        }
        Require((confirmedProof || unknown > 0) && !row.Read());
    }
    if (confirmedProof)
    {
        Require(through == first - 1);
        cmd.CommandText = """
            SELECT p.FirstOffset,p.LastOffset,p.PointCount,p.PayloadSha256
            FROM ReceiptProof p JOIN ReceiptBatch b ON b.BatchId=p.BatchId
            WHERE p.BatchId=$id AND p.AckThrough IS NULL AND p.EntrySha256=b.EntrySha256
            LIMIT 2
            """;
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        using var proof = cmd.ExecuteReader();
        Require(proof.Read() && proof.GetInt64(0) == first && proof.GetInt64(1) == first + count - 1
            && proof.GetInt64(2) == count && SHA256.HashData(payload).AsSpan().SequenceEqual((byte[])proof[3])
            && !proof.Read());
    }
    cmd.CommandText = """
        SELECT s.PointIndex,s.MessageId,s.OriginalIndex,s.TenantId,s.DeviceId,r.Status,r.CompletedAtUnixMs,r.Fingerprint
        FROM ReceiptSource s LEFT JOIN RuleExecution r ON r.MessageId=s.MessageId AND r.TenantId=s.TenantId AND r.DeviceId=s.DeviceId
        WHERE s.BatchId=$id ORDER BY s.PointIndex LIMIT 641
        """;
    cmd.Parameters.Clear();
    cmd.Parameters.AddWithValue("$id", id.ToString("D"));
    using var rows = cmd.ExecuteReader();
    int started = 0, completed = 0;
    for (int i = 0; i < count; i++)
    {
        token.ThrowIfCancellationRequested();
        Require(rows.Read() && rows.GetInt32(0) == i && rows.GetString(1) == sources[i].Message
            && rows.GetInt32(2) == 0 && rows.GetString(3) == sources[i].Tenant.ToString("D")
            && rows.GetString(4) == sources[i].Device.ToString("D"));
        if (!rows.IsDBNull(5))
        {
            Require(rows.GetString(7) is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit));
            if (rows.GetString(5) == "started" && rows.IsDBNull(6))
            {
                if (started++ < 8) Console.WriteLine($"ruleStartedOffset={first + i}");
            }
            else if (rows.GetString(5) == "completed" && !rows.IsDBNull(6)) completed++;
            else throw new InvalidDataException();
        }
    }
    Require(!rows.Read());
    return new(id, database, endpoint, through, payload, points, unknown, started, completed);
}

/// <summary>核对服务端全批回执。索引可以乱序，但不能重缺、带错误码或混入其他请求。</summary>
static void VerifyReceipt(JsonElement root, Guid id, string digest, int count)
{
    var items = root.GetProperty("items");
    Require(root.GetProperty("batchId").GetGuid() == id
        && string.Equals(root.GetProperty("payloadSha256").GetString(), digest, StringComparison.OrdinalIgnoreCase)
        && items.GetArrayLength() == count && count is >= 1 and <= 640);
    var seen = new bool[count];
    foreach (var item in items.EnumerateArray())
    {
        int index = item.GetProperty("index").GetInt32();
        Require((uint)index < (uint)count && !seen[index] && item.GetProperty("status").GetString() == "confirmed"
            && (!item.TryGetProperty("errorCode", out var code) || code.ValueKind == JsonValueKind.Null));
        seen[index] = true;
    }
}

/// <summary>只在受保护的 Linux 目录中新建一份原始请求，拒绝覆盖、跟随文件链接或向控制台输出。</summary>
static void Export(byte[] payload, string path)
{
    if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path))
        throw new InvalidOperationException();
    var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(path))!);
    Require(directory.Exists && directory.LinkTarget == null
        && (File.GetUnixFileMode(directory.FullName) & (UnixFileMode)0x3F) == 0);
    using var output = new FileStream(path, new FileStreamOptions
    {
        Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
    });
    output.Write(payload);
    output.Flush(true);
}

/// <summary>只使用与 SQLite 目标完全一致的已有远程连接和 Bearer，禁止代理、重定向及跨目标使用。</summary>
static HttpClient OpenClient(Batch original, string? settings)
{
    string? connection = Environment.GetEnvironmentVariable("ConnectionStrings__TelemetryStorage");
    if (settings != null)
    {
        Require(new FileInfo(settings).Length is > 0 and <= 1048576);
        using var config = JsonDocument.Parse(File.ReadAllBytes(settings),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, AllowDuplicateProperties = false });
        connection = config.RootElement.GetProperty("ConnectionStrings").GetProperty("TelemetryStorage").GetString();
    }
    var builder = new SndbConnectionStringBuilder(connection);
    var url = new Uri(builder.ResolveBaseUrl(), UriKind.Absolute);
    Require(builder.ResolveMode() == SndbProviderMode.Remote && string.IsNullOrWhiteSpace(builder.Username)
        && !string.IsNullOrWhiteSpace(builder.Token) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0
        && url.AbsoluteUri.TrimEnd('/') == original.Endpoint && builder.ResolveDatabase() == original.Database
        && original.Database is not ("" or "." or ".."));
    string Option(string key) => builder.TryGetValue(key, out var value) ? value.ToString()!.Trim() : "";
    string prefix = new[] { Option("MeasurementPrefix"), Option("Measurement"), Option("MeasurementName") }
        .FirstOrDefault(s => s.Length > 0) ?? "TelemetryData";
    Require(original.Points.All(p => p.Measurement == $"{prefix}_{p.Device:N}"));
    var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
    {
        BaseAddress = url, Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 1024 * 1024
    };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", builder.Token);
    return client;
}

/// <summary>每个毫秒组只做串行只读查询。缺字段和结果超限都可能返回 422，须另查摄取键后才能判断未见。</summary>
async Task InspectAsync(HttpClient client, string database, Point[] group, Observation[] all)
{
    var first = group[0];
    var dbPath = $"/v1/db/{Uri.EscapeDataString(database)}";
    var path = $"{dbPath}/measurements/{Uri.EscapeDataString(first.Measurement)}/points-at";
    var names = group.SelectMany(p => p.Fields.EnumerateObject().Select(f => f.Name))
        .Where(n => n != Key).Distinct(StringComparer.Ordinal).ToArray();
    foreach (var point in group)
        all[point.Index] = new("UNVERIFIED", -1);

    async Task<(HttpStatusCode Code, JsonElement Columns)> ReadAsync(string[] fields)
    {
        token.ThrowIfCancellationRequested();
        Require(++requests <= 2560);
        using var response = await client.PostAsJsonAsync(path, new { timestamp = first.Timestamp, fields, limit = 128 }, token);
        if (response.StatusCode != HttpStatusCode.OK)
            return (response.StatusCode, default);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token), strict);
        var columns = doc.RootElement.GetProperty("fields");
        Require(doc.RootElement.GetProperty("timestamp").GetInt64() == first.Timestamp
            && columns.GetArrayLength() == fields.Length);
        for (int i = 0; i < fields.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Require(columns[i].GetProperty("name").GetString() == fields[i]
                && columns[i].GetProperty("values").GetArrayLength() is >= 1 and <= 128);
        }
        return (response.StatusCode, columns.Clone());
    }

    var data = await ReadAsync(names.Length <= 511 ? [Key, .. names] : [Key]);
    if ((int)data.Code == 422 && names.Length <= 511)
        data = await ReadAsync([Key]);
    if ((int)data.Code == 422)
    {
        // SQL 合并同毫秒数据，不能证明命中次数。只用无过滤键的精确时间窗空结果补充“未见”证据。
        Require(++requests <= 2560);
        var name = first.Measurement;
        Require(name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
        string sql = FormattableString.Invariant($"SELECT time, \"{Key}\" FROM \"{name}\" WHERE time >= {first.Timestamp} AND time < {first.Timestamp + 1} LIMIT 1");
        using var response = await client.PostAsJsonAsync(dbPath + "/sql", new { sql }, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException(null, null, response.StatusCode);
        if (IsEmptySelect(await response.Content.ReadAsStringAsync(token)))
            foreach (var point in group)
                all[point.Index] = new("NOT_SEEN", 0);
        return;
    }
    if (data.Code != HttpStatusCode.OK)
        throw new HttpRequestException(null, null, data.Code);
    var keys = GetKeys(data.Columns);
    var present = group.Where(p => keys.Contains(p.Message, StringComparer.Ordinal)).ToArray();
    if (data.Columns.GetArrayLength() == 1 && present.Length > 0)
    {
        var selected = present.SelectMany(p => p.Fields.EnumerateObject().Select(f => f.Name))
            .Where(n => n != Key).Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length is >= 1 and <= 511 && selected.Length < names.Length)
        {
            var subset = await ReadAsync([Key, .. selected]);
            if (subset.Code == HttpStatusCode.OK && GetKeys(subset.Columns).SequenceEqual(keys))
                data = subset;
        }
    }
    Compare(group, data.Columns, all);
}

/// <summary>只有包含完整起止帧、目标列名且未截断的精确毫秒零行结果才算未见。</summary>
bool IsEmptySelect(string text)
{
    var lines = text.Split('\n', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (lines.Length != 2)
        return false;
    using var start = JsonDocument.Parse(lines[0], strict);
    using var end = JsonDocument.Parse(lines[1], strict);
    var meta = start.RootElement;
    var last = end.RootElement;
    return meta.GetProperty("type").GetString() == "meta"
        && meta.GetProperty("columns").EnumerateArray().Select(n => n.GetString()).SequenceEqual(new[] { "time", Key })
        && last.GetProperty("type").GetString() == "end" && last.GetProperty("rowCount").GetInt64() == 0
        && last.GetProperty("recordsAffected").GetInt32() == -1
        && (!last.TryGetProperty("truncated", out var truncated) || truncated.ValueKind == JsonValueKind.False);
}

static string[] GetKeys(JsonElement columns)
{
    var key = columns[0];
    Require(key.GetProperty("name").GetString() == Key && key.GetProperty("type").GetString() == "string");
    return key.GetProperty("values").EnumerateArray().Select(v => v.GetString() ?? throw new InvalidDataException()).ToArray();
}

/// <summary>原始点同毫秒按列独立保存。仅当全部键和稀疏列顺序均可解释时标为匹配，额外键不能拼接成行。</summary>
void Compare(Point[] group, JsonElement columns, Observation[] all)
{
    var keys = GetKeys(columns);
    var present = group.Where(p => keys.Contains(p.Message, StringComparer.Ordinal)).ToArray();
    var aligned = keys.SequenceEqual(present.Select(p => p.Message));
    foreach (var p in group)
    {
        token.ThrowIfCancellationRequested();
        int hits = keys.Count(k => k == p.Message);
        all[p.Index] = new(hits switch { 0 => "NOT_SEEN", > 1 => "DUPLICATE", _ => "AMBIGUOUS" }, hits);
    }
    if (!aligned || columns.GetArrayLength() <= 1)
        return;
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var mismatches = new HashSet<int>();
    foreach (var column in columns.EnumerateArray().Skip(1))
    {
        token.ThrowIfCancellationRequested();
        string name = column.GetProperty("name").GetString()!;
        string type = column.GetProperty("type").GetString()!;
        var values = column.GetProperty("values");
        var expected = present.Where(p => p.Fields.TryGetProperty(name, out _)).ToArray();
        if (!seen.Add(name) || values.GetArrayLength() != expected.Length)
            return;
        for (int i = 0; i < expected.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!EqualValue(expected[i].Fields.GetProperty(name), values[i], type, confirmedProof))
                mismatches.Add(expected[i].Index);
        }
    }
    foreach (var p in present)
    {
        token.ThrowIfCancellationRequested();
        if (p.Fields.EnumerateObject().All(f => f.Name == Key || seen.Contains(f.Name)))
            all[p.Index] = new(mismatches.Contains(p.Index) ? "VALUE_MISMATCH" : "MATCH", 1);
    }
}

static bool EqualValue(JsonElement expected, JsonElement observed, string type, bool strictTypes)
{
    if (expected.ValueKind != observed.ValueKind)
        return false;
    return type switch
    {
        "string" when expected.ValueKind == JsonValueKind.String => expected.GetString() == observed.GetString(),
        "boolean" when expected.ValueKind is JsonValueKind.True or JsonValueKind.False => true,
        "int64" when expected.ValueKind == JsonValueKind.Number => expected.TryGetInt64(out var a)
            && observed.TryGetInt64(out var b) && a == b,
        "float64" when expected.ValueKind == JsonValueKind.Number => double.IsFinite(observed.GetDouble())
            && expected.GetDouble() == observed.GetDouble()
            && (!expected.TryGetInt64(out var n) || (!strictTypes && (Int128)(double)n == n)),
        _ => false
    };
}

static void Require(bool condition)
{
    if (!condition) throw new InvalidDataException();
}

int SelfTest()
{
    var id = Guid.NewGuid();
    var digest = Convert.ToHexString(SHA256.HashData("sample"u8));
    JsonElement Receipt(int second = 0, string status = "confirmed", string? errorCode = null) =>
        JsonSerializer.SerializeToElement(new { batchId = id, payloadSha256 = digest, items = new object[] {
            new { index = 1, status = "confirmed" }, new { index = second, status, errorCode }
        } });
    VerifyReceipt(Receipt(), id, digest.ToLowerInvariant(), 2);
    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException();
    }
    Reject(() => VerifyReceipt(Receipt(), Guid.Empty, digest, 2));
    Reject(() => VerifyReceipt(Receipt(), id, "bad", 2));
    Reject(() => VerifyReceipt(Receipt(), id, digest, 1));
    Reject(() => VerifyReceipt(Receipt(1), id, digest, 2));
    Reject(() => VerifyReceipt(Receipt(-1), id, digest, 2));
    Reject(() => VerifyReceipt(Receipt(status: "unknown"), id, digest, 2));
    Reject(() => VerifyReceipt(Receipt(errorCode: "bad"), id, digest, 2));
    var integer = JsonSerializer.SerializeToElement(1L);
    Require(!EqualValue(integer, integer, "float64", true) && EqualValue(integer, integer, "float64", false));
    var field = JsonSerializer.SerializeToElement(new { x = 1L });
    var sample = new Point(0, Guid.Empty, "synthetic", 100, "test", field);
    var output = new Observation[2];
    var columns = JsonSerializer.SerializeToElement(new object[] {
        new { name = Key, type = "string", values = new[] { "test" } },
        new { name = "x", type = "int64", values = new[] { 1L } }
    });
    Compare([sample], columns, output);
    Require(output[0] == new Observation("MATCH", 1));
    Compare([sample, sample with { Index = 1, Message = "other" }], columns, output);
    Require(output[1] == new Observation("NOT_SEEN", 0));
    Compare([sample with { Fields = JsonSerializer.SerializeToElement(new { x = 2L }) }], columns, output);
    Require(output[0] == new Observation("VALUE_MISMATCH", 1));
    Compare([sample], JsonSerializer.SerializeToElement(new[] {
        new { name = Key, type = "string", values = new[] { "test", "test" } }
    }), output);
    Require(output[0] == new Observation("DUPLICATE", 2));
    Require(IsEmptySelect("{\"type\":\"meta\",\"columns\":[\"time\",\"__iotsharp_ingestion_key\"]}\n{\"type\":\"end\",\"rowCount\":0,\"recordsAffected\":-1}\n"));
    Console.WriteLine("selfTest=passed");
    return 0;
}

sealed record Point(int Index, Guid Device, string Measurement, long Timestamp, string Message, JsonElement Fields);
sealed record Batch(Guid Id, string Database, string Endpoint, long Through, byte[] Payload, Point[] Points,
    int Unknown, int Started, int Completed);
readonly record struct Observation(string Status, int Hits);
