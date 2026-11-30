#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

const string defaultSource = "http://127.0.0.1:35080/v1/db/iotsharp/sql";
const string defaultTarget = "http://127.0.0.1:25080/v1/db/iotsharp/sql";
const string defaultToken = "iotsharp_sonnetdb_dev_token_change_me";
var skippedTables = new HashSet<string>(StringComparer.Ordinal)
{
    "__EFMigrationsHistory", "DataStorage", "TelemetryData", "Device", "DeviceIdentities", "ProduceDataMappings",
    "DeviceDiagrams", "DeviceGraphs", "DeviceGraphToolBoxes", "DeviceModelCommands", "DeviceModels", "DevicePortMappings",
    "DevicePorts", "DeviceRules", "SubscriptionEvents", "SubscriptionTasks"
};
string[] preferredOrder =
[
    "AspNetRoles", "AspNetUsers", "AspNetRoleClaims", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserTokens",
    "AspNetUserRoles", "Tenant", "Customer", "Relationship", "BaseDictionaryGroups", "BaseDictionaries",
    "Produces", "ProduceDictionaries", "Assets", "AssetRelations", "AISettings", "RefreshTokens", "Alarms", "BaseEvents",
    "AuditLog", "DynamicFormInfos", "DynamicFormFieldInfos", "DynamicFormFieldValueInfos", "Flows", "FlowRules",
    "FlowOperations", "RuleTaskExecutors", "EdgeNodes"
];

string sourceUrl = defaultSource;
string targetUrl = defaultTarget;
string token = Environment.GetEnvironmentVariable("SONNETDB_MIGRATION_TOKEN") ?? defaultToken;
int timeout = 15;
int batchSize = 50;
bool migrate = false;
bool forceNonempty = false;

try
{
    for (int index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--source-url": sourceUrl = ReadValue(ref index); break;
            case "--target-url": targetUrl = ReadValue(ref index); break;
            case "--token": token = ReadValue(ref index); break;
            case "--timeout": timeout = ReadPositiveInteger(ref index); break;
            case "--batch-size": batchSize = ReadPositiveInteger(ref index); break;
            case "--migrate": migrate = true; break;
            case "--force-nonempty": forceNonempty = true; break;
            case "-h" or "--help":
                Console.WriteLine("dotnet tools/SonnetDbApiMigrate.cs -- [--source-url URL] [--target-url URL] [--token TOKEN] [--timeout SECONDS] [--batch-size ROWS] [--migrate] [--force-nonempty]");
                return 0;
            default: throw new ArgumentException($"未知参数 {args[index]}。");
        }
    }

    Uri source = ParseEndpoint(sourceUrl);
    Uri target = ParseEndpoint(targetUrl);
    if (source == target && migrate)
        throw new ArgumentException("迁移的源和目标不能相同。");

    using var cancellation = new CancellationTokenSource(TimeSpan.FromHours(1));
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
    using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(timeout),
        MaxResponseContentBufferSize = 64 * 1024 * 1024
    };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    var started = Stopwatch.StartNew();
    var transport = new SqlTransport(client, cancellation.Token);
    var sourceTables = (await transport.ExecuteAsync(source, "SHOW TABLES")).Rows.Select(ReadFirstString).ToHashSet();
    var targetTables = (await transport.ExecuteAsync(target, "SHOW TABLES")).Rows.Select(ReadFirstString).ToHashSet();
    var plan = new List<TablePlan>();
    var skipped = new List<string>();

    foreach (string sourceTable in preferredOrder.Where(sourceTables.Contains).Concat(sourceTables.Order(StringComparer.Ordinal)).Distinct())
    {
        cancellation.Token.ThrowIfCancellationRequested();
        string targetTable = sourceTable switch { "Produces" => "Products", "ProduceDictionaries" => "ProductDictionaries", _ => sourceTable };
        string mapping = $"{sourceTable} -> {targetTable}";
        if (skippedTables.Contains(sourceTable) || !targetTables.Contains(targetTable))
        {
            skipped.Add($"{mapping} reason={(skippedTables.Contains(sourceTable) ? "skip_policy" : "target_missing")}");
            continue;
        }
        long sourceCount = await transport.CountAsync(source, sourceTable);
        if (sourceCount == 0)
        {
            skipped.Add($"{mapping} reason=empty");
            continue;
        }

        string[] sourceColumns = await transport.ColumnsAsync(source, sourceTable);
        var targetColumns = (await transport.ColumnsAsync(target, targetTable)).ToHashSet();
        var columns = sourceColumns.Select(column => new ColumnMap(column, (sourceTable, column) switch
        {
            ("Produces", "ProduceToken") => "ProductToken",
            ("ProduceDictionaries", "ProduceId") => "ProductId",
            _ => column
        })).Where(column => targetColumns.Contains(column.Target)).ToArray();
        if (columns.Length == 0)
        {
            skipped.Add($"{mapping} reason=no_common_columns");
            continue;
        }
        plan.Add(new(sourceTable, targetTable, sourceCount, await transport.CountAsync(target, targetTable), columns));
    }

    Console.WriteLine("PLAN");
    foreach (TablePlan table in plan)
    {
        string columns = string.Join(",", table.Columns.Select(column => column.Source == column.Target ? column.Source : $"{column.Source}={column.Target}"));
        Console.WriteLine($"{table.Source} -> {table.Target} source={table.SourceCount} target={table.TargetCount} columns={columns}");
    }
    Console.WriteLine("SKIPPED");
    foreach (string entry in skipped)
        Console.WriteLine(entry);

    if (migrate)
    {
        if (!forceNonempty && plan.FirstOrDefault(table => table.TargetCount != 0) is { } occupied)
            throw new InvalidOperationException($"目标表 {occupied.Target} 有 {occupied.TargetCount} 行。追加需要 --force-nonempty。");
        long inserted = 0;
        foreach (TablePlan table in plan)
        {
            cancellation.Token.ThrowIfCancellationRequested();
            Console.WriteLine($"MIGRATE {table.Source} -> {table.Target} rows={table.SourceCount} columns={table.Columns.Length}");
            string sourceColumns = string.Join(", ", table.Columns.Select(column => SqlTransport.Quote(column.Source)));
            string targetColumns = string.Join(", ", table.Columns.Select(column => SqlTransport.Quote(column.Target)));
            var rows = (await transport.ExecuteAsync(source, FormattableString.Invariant($"SELECT {sourceColumns} FROM {SqlTransport.Quote(table.Source)} LIMIT {table.SourceCount}"))).Rows;
            if (rows.Count != table.SourceCount || rows.Any(row => row.GetArrayLength() != table.Columns.Length))
                throw new InvalidOperationException($"源表 {table.Source} 的行数或列数与计划不符。");

            foreach (JsonElement[] batch in rows.Chunk(batchSize))
            {
                cancellation.Token.ThrowIfCancellationRequested();
                string values = string.Join(", ", batch.Select(row => "(" + string.Join(", ", row.EnumerateArray().Select(SqlLiteral)) + ")"));
                var result = await transport.ExecuteAsync(target, $"INSERT INTO {SqlTransport.Quote(table.Target)} ({targetColumns}) VALUES {values}");
                if (result.RecordsAffected != batch.Length)
                    throw new InvalidOperationException($"目标表 {table.Target} 此批影响 {result.RecordsAffected} 行，预期 {batch.Length} 行。");
                inserted += result.RecordsAffected;
            }
            Console.WriteLine($"DONE {table.Source} -> {table.Target} inserted={table.SourceCount}");
        }
        Console.WriteLine($"INSERTED {inserted}");
    }
    else
    {
        Console.WriteLine("DRY_RUN");
    }
    Console.WriteLine(FormattableString.Invariant($"ELAPSED {started.Elapsed.TotalSeconds:F2}s"));
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("迁移操作已取消或超时。");
    return 1;
}
catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine($"ERROR: {error.Message}");
    return 1;
}

string ReadValue(ref int index)
{
    string option = args[index++];
    return index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal)
        ? args[index] : throw new ArgumentException($"参数 {option} 缺少值。");
}

int ReadPositiveInteger(ref int index) => int.TryParse(ReadValue(ref index), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
    ? value : throw new ArgumentException("超时和批大小必须是正整数。");

static Uri ParseEndpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var endpoint)
    && endpoint.Scheme is "http" or "https" && endpoint.UserInfo.Length == 0 && endpoint.Fragment.Length == 0
    ? endpoint : throw new ArgumentException("SQL 端点必须是完整 HTTP(S) URL。");

static string ReadFirstString(JsonElement row) => row[0].GetString() ?? throw new JsonException("表名缺失。");

static string SqlLiteral(JsonElement value) => value.ValueKind switch
{
    JsonValueKind.Null => "NULL",
    JsonValueKind.True => "TRUE",
    JsonValueKind.False => "FALSE",
    JsonValueKind.Number => value.GetRawText(),
    JsonValueKind.String => "'" + value.GetString()!.Replace("'", "''") + "'",
    _ => "'" + value.GetRawText().Replace("'", "''") + "'"
};

internal sealed class SqlTransport(HttpClient client, CancellationToken cancellation)
{
    /// <summary>执行 SQL 并读取 SonnetDB 的逐行 JSON 回执。</summary>
    public async Task<SqlResult> ExecuteAsync(Uri endpoint, string sql)
    {
        using var response = await client.PostAsJsonAsync(endpoint, new { sql }, cancellation);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"SQL 端点返回 HTTP {(int)response.StatusCode}。");

        using var reader = new StringReader(await response.Content.ReadAsStringAsync(cancellation));
        var rows = new List<JsonElement>();
        string[] columns = [];
        long affected = 0;
        for (string? line = reader.ReadLine(); line is not null; line = reader.ReadLine())
        {
            cancellation.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var document = JsonDocument.Parse(line);
            var item = document.RootElement;
            if (item.ValueKind == JsonValueKind.Array)
            {
                rows.Add(item.Clone());
                continue;
            }
            if (item.TryGetProperty("error", out var error) && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
                throw new InvalidOperationException("SonnetDB 返回 SQL 执行错误。");
            if (!item.TryGetProperty("type", out var type))
                continue;
            if (type.ValueEquals("meta") && item.TryGetProperty("columns", out var metadata) && metadata.ValueKind == JsonValueKind.Array)
                columns = metadata.EnumerateArray().Select(column => column.GetString() ?? "").ToArray();
            if (type.ValueEquals("end") && item.TryGetProperty("recordsAffected", out var count))
                affected = count.GetInt64();
        }
        return new(columns, rows, affected);
    }

    public async Task<long> CountAsync(Uri endpoint, string table)
    {
        var result = await ExecuteAsync(endpoint, $"SELECT COUNT(*) AS Count FROM {Quote(table)}");
        if (result.Rows.Count == 0)
            return 0;
        JsonElement count = result.Rows[0][0];
        return count.ValueKind == JsonValueKind.String
            ? long.Parse(count.GetString()!, CultureInfo.InvariantCulture)
            : count.GetInt64();
    }

    public async Task<string[]> ColumnsAsync(Uri endpoint, string table)
    {
        var result = await ExecuteAsync(endpoint, $"DESCRIBE TABLE {Quote(table)}");
        int index = Array.FindIndex(result.Columns, name => name.Equals("name", StringComparison.OrdinalIgnoreCase)
            || name.Equals("column_name", StringComparison.OrdinalIgnoreCase));
        int nameIndex = Math.Max(index, 0);
        return result.Rows.Select(row => row[nameIndex].GetString() ?? throw new JsonException("列名缺失。")).ToArray();
    }

    public static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}

internal sealed record SqlResult(string[] Columns, List<JsonElement> Rows, long RecordsAffected);
internal sealed record ColumnMap(string Source, string Target);
internal sealed record TablePlan(string Source, string Target, long SourceCount, long TargetCount, ColumnMap[] Columns);
