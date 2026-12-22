#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.Storage;
using SonnetDB.Data.Mq;

namespace IoTSharp.Services;

/// <summary>独立进程只读核验主遥测未确认窗口。只接受显式指定的远程审计账号，不装载宿主配置。</summary>
internal static class TelemetryAudit
{
    /// <summary>统计模式只读一次位点。窗口模式在核验前后检查位点，仅完整匹配且当前无绑定时返回 0。</summary>
    internal static async Task<int> RunAsync(string[] args, TextWriter output, Func<string, string?> environment,
        CancellationToken cancellationToken, HttpMessageHandler? transport = null)
    {
        var statsOnly = args is ["--audit-telemetry", "stats"];
        var physical = args is ["--audit-telemetry", _, _, "--physical"];
        var checkSuffix = physical || args is ["--audit-telemetry", _, _, "--check-suffix"];
        long start = 0;
        int count = 0;
        if (!statsOnly && ((!checkSuffix && args.Length != 3) || args[0] != "--audit-telemetry"
            || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out start)
            || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out count)
            || count is < 1 or > 1000 || start > long.MaxValue - count))
        {
            output.WriteLine("usage: --audit-telemetry stats | --audit-telemetry <start> <count 1..1000> [--check-suffix|--physical]");
            return 2;
        }

        if (!SonnetMqPartitionLayout.TryReadAudit(environment, out var layout))
        {
            output.WriteLine("{\"stage\":\"partition\",\"status\":\"UNKNOWN\"}");
            return 2;
        }
        string topic = layout.TelemetryTopic;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        int matched = 0;
        int physicalGroups = 0, physicalMessages = 0;
        int suffixChecked = 0, suffixPresent = 0;
        int suffixValuesMatched = 0, suffixSameMillisecond = 0, suffixEmpty = 0;
        var missing = new System.Collections.Generic.List<int>();
        var different = new System.Collections.Generic.List<int>();
        long? firstStoredInSuffix = null;
        long? nextOffset = null, consumerOffset = null;
        string bindings = "UNKNOWN", stage = "configuration";
        try
        {
            string Required(string key) => environment("IOTSHARP_AUDIT_" + key) is { } value
                && !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException();
            var endpoint = new Uri(Required("ENDPOINT"), UriKind.Absolute);
            if ((endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback))
                || endpoint.UserInfo.Length != 0 || endpoint.AbsolutePath != "/" || endpoint.Query.Length != 0
                || endpoint.Fragment.Length != 0)
                throw new InvalidDataException();
            var group = Required("GROUP");
            var mq = $"v1/db/{Name(Required("MQ_DATABASE"))}/mq/{topic}/";
            // 5.2.0 远程 ADO 默认允许自动重定向，审计命令仅向已指定的源发送固定的只读请求。
            using var client = new HttpClient(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = endpoint,
                Timeout = TimeSpan.FromSeconds(12),
                MaxResponseContentBufferSize = 16 * 1024 * 1024
            };
            client.DefaultRequestHeaders.Authorization = environment("IOTSHARP_AUDIT_TOKEN") is { Length: > 0 } bearer
                ? new AuthenticationHeaderValue("Bearer", bearer)
                : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(
                    Required("USER") + ":" + Required("PASSWORD"))));

            async Task<long> CheckCursorAsync()
            {
                using var stats = JsonDocument.Parse(await PostAsync(client, mq + "stats", new { }, token));
                var root = stats.RootElement;
                if (root.GetProperty("topic").GetString() != topic)
                    throw new InvalidDataException();
                var next = root.GetProperty("nextOffset").GetInt64();
                var retained = root.GetProperty("messageCount").GetInt64();
                consumerOffset = root.GetProperty("consumerOffsets").GetProperty(group).GetInt64();
                if (next < 0 || retained < 0 || retained > next || nextOffset > next)
                    throw new InvalidDataException();
                nextOffset = next;
                var earliest = next - retained;
                if (consumerOffset < earliest || consumerOffset > next
                    || !statsOnly && (consumerOffset != start || next < start + count))
                    throw new InvalidDataException();
                return earliest;
            }

            stage = "stats";
            var earliestOffset = await CheckCursorAsync();
            if (statsOnly)
            {
                // 计数取自同一个 stats 响应。位点推进还可能来自死信或对账，不能作为业务完成率。
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    stage, topic, dataPartitions = layout.Count, partitionIndex = layout.Index,
                    sampledAtUtc = DateTimeOffset.UtcNow, earliestOffset, nextOffset, consumerOffset,
                    backlog = nextOffset - consumerOffset, historicalRuleEffects = "UNKNOWN"
                }));
                return 0;
            }
            stage = "configuration";
            var tsDatabase = Name(Required("TS_DATABASE"));
            var timeseries = $"v1/db/{tsDatabase}/sql";
            var control = $"v1/db/{Name(Required("CONTROL_DATABASE"))}/sql";
            var prefix = Name(environment("IOTSHARP_AUDIT_MEASUREMENT_PREFIX") ?? "TelemetryData");
            stage = "browse";
            using var batch = JsonDocument.Parse(await PostAsync(client, mq + "browse", new { fromOffset = start, maxCount = count }, token));
            var messages = batch.RootElement.GetProperty("messages");
            if (messages.GetArrayLength() != count)
                throw new InvalidDataException();
            var subscription = new SonnetMqSubscription(topic, SonnetMqEventKinds.TelemetryData);
            var data = new PlayloadData[count];
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = messages[i].Deserialize<SndbMqMessage>(JsonSerializerOptions.Web) ?? throw new InvalidDataException();
                if (item.Offset != start + i || item.Topic != topic || item.TimestampUtc == default
                    || item.Headers is null || item.Payload is not { Length: > 0 and <= 1048576 })
                    throw new InvalidDataException();
                // PlayloadData 缺省 ts 会取当前时间，缺失的原始时间不能成为对账证据。
                using var payload = JsonDocument.Parse(item.Payload);
                if (!payload.RootElement.TryGetProperty("ts", out var ts) || !ts.TryGetDateTime(out _))
                    throw new InvalidDataException();
                data[i] = SonnetMqEventBusWorker.ReadTelemetryData(subscription, item);
                if (!layout.MatchesDevice(data[i].DeviceId))
                    throw new InvalidDataException();
            }

            stage = "bindings";
            var ids = string.Join(",", data.Select(d => d.DeviceId).Distinct().Select(id => $"'{id:D}'"));
            var rules = await SelectAsync(client, control,
                $"SELECT dr.\"DeviceId\" AS \"DeviceId\" FROM \"DeviceRules\" dr INNER JOIN \"FlowRules\" fr ON dr.\"FlowRuleRuleId\" = fr.\"RuleId\" "
                + $"WHERE dr.\"DeviceId\" IN ({ids}) AND fr.\"MountType\" IN ({(int)EventType.Telemetry},{(int)EventType.TelemetryArray}) LIMIT 1",
                ["DeviceId"], token);
            bindings = rules.Length == 0 ? "NONE" : "PRESENT";

            // 只按列定义推导写入目标，不能在值不符时轮流试探后缀，误认其他指标。
            stage = "schema";
            foreach (var device in Enumerable.Range(0, data.Length).GroupBy(i => data[i].DeviceId))
            {
                token.ThrowIfCancellationRequested();
                var schema = await SelectAsync(client, timeseries, $"DESCRIBE MEASUREMENT \"{prefix}_{device.Key:N}\"",
                    ["column_name", "column_type", "data_type"], token, maxRows: 4096);
                var project = SonnetDBStorage.CreateVerificationProjection(schema.Select(row =>
                    (row[0].GetString()!, row[1].GetString()!, row[2].GetString()!)));
                foreach (var index in device)
                    data[index] = project(data[index]);
            }

            var collisions = physical ? SonnetDBStorage.SameMillisecondGroups(data) : null;
            if (collisions != null)
            {
                stage = "physical";
                foreach (var groupAtTime in collisions.Values)
                {
                    token.ThrowIfCancellationRequested();
                    if (!await SonnetDBStorage.VerifyPhysicalGroupAsync(client, tsDatabase,
                        $"{prefix}_{groupAtTime[0].DeviceId:N}", groupAtTime, token))
                        throw new InvalidDataException();
                    physicalGroups++;
                    physicalMessages += groupAtTime.Length;
                }
            }
            stage = "points";
            foreach (var point in data)
            {
                token.ThrowIfCancellationRequested();
                if (collisions?.ContainsKey((point.DeviceId, SonnetDBStorage.ToUnixMilliseconds(point.ts))) != true
                    && !await MatchesAsync(client, timeseries, prefix, point, token))
                    break;
                matched++;
            }
            if (checkSuffix && matched < count)
            {
                // 包括首个不匹配点。即使该点因字段值不同未通过核验，也不能视作尚未写入。
                stage = "suffix";
                var lastAtTime = data.Select((point, index) => (point.DeviceId, Millisecond: SonnetDBStorage.ToUnixMilliseconds(point.ts), index))
                    .GroupBy(item => (item.DeviceId, item.Millisecond))
                    .ToDictionary(g => g.Key, g => g.Last().index);
                for (var i = matched; i < data.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (await HasStoredKeyAsync(client, timeseries, prefix, data[i], token))
                    {
                        suffixPresent++;
                        firstStoredInSuffix ??= start + i;
                        if (await MatchesAsync(client, timeseries, prefix, data[i], token))
                            suffixValuesMatched++;
                        else if (different.Count < 32)
                            different.Add(i);
                    }
                    else
                    {
                        if (missing.Count < 32)
                            missing.Add(i);
                        if (lastAtTime[(data[i].DeviceId, SonnetDBStorage.ToUnixMilliseconds(data[i].ts))] > i)
                            suffixSameMillisecond++;
                        if (data[i].MsgBody.Count == 0)
                            suffixEmpty++;
                    }
                    suffixChecked++;
                }
            }
            stage = "recheck";
            await CheckCursorAsync();
            stage = "complete";
        }
        catch (Exception)
        {
            // HTTP、SQL 和解码异常可能含凭据或原始数据，永远只输出阶段与已核验数量。
            if (statsOnly)
            {
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    stage, topic, dataPartitions = layout.Count, partitionIndex = layout.Index, nextOffset, consumerOffset, status = "UNKNOWN"
                }));
                return 1;
            }
        }
        bool complete = stage == "complete";
        output.WriteLine(JsonSerializer.Serialize(new
        {
            stage, topic, dataPartitions = layout.Count, partitionIndex = layout.Index,
            start, count, nextOffset, consumerOffset, matchedPrefix = matched,
            firstUnverifiedOffset = matched < count ? start + matched : (long?)null,
            suffixChecked, suffixPresent, firstStoredInSuffix,
            suffixValuesMatched, suffixSameMillisecond, suffixEmpty, missing, different,
            physicalGroups, physicalMessages,
            currentBindings = bindings, historicalRuleEffects = "UNKNOWN",
            storage = complete ? matched == count ? "MATCH" : "MISMATCH" : "UNKNOWN"
        }));
        return complete && matched == count && bindings == "NONE" ? 0 : 1;
    }

    /// <summary>输入名称仅允许安全的独立标识符，拒绝路径、SQL 片段和转义序列。</summary>
    private static string Name(string value) => value.Length is > 0 and <= 256
        && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '-') ? value : throw new InvalidDataException();

    /// <summary>只查原设备、原始毫秒和队列摄取键，避免未写入的字段尚未建列导致后缀检查中断。</summary>
    private static async Task<bool> HasStoredKeyAsync(HttpClient client, string path, string prefix,
        PlayloadData point, CancellationToken token)
    {
        if (point.DeviceId == Guid.Empty || point.ts == default || string.IsNullOrEmpty(point.IngestionKey))
            throw new InvalidDataException();
        var time = SonnetDBStorage.ToUnixMilliseconds(point.ts);
        var key = SonnetDBStorage.IngestionKeyField;
        var sql = FormattableString.Invariant($"SELECT time, \"{key}\" FROM \"{prefix}_{point.DeviceId:N}\" WHERE time >= {time} AND time < {time + 1} AND \"{key}\" = '{point.IngestionKey}' LIMIT 2");
        var rows = await SelectAsync(client, path, sql, ["time", key], token);
        if (rows.Any(row => row[0].GetInt64() != time || row[1].GetString() != point.IngestionKey))
            throw new InvalidDataException();
        return rows.Length > 0;
    }

    /// <summary>复用启动恢复的设备、时间、摄取键和字段值校验，单个点必须唯一。</summary>
    private static async Task<bool> MatchesAsync(HttpClient client, string path, string prefix,
        PlayloadData point, CancellationToken token)
    {
        if (!SonnetDBStorage.TryGetVerificationFields(point, out var fields))
            return false;
        var time = SonnetDBStorage.ToUnixMilliseconds(point.ts);
        var columns = fields.Select(f => Name(f.KeyName)).ToArray();
        var projection = string.Join(", ", columns.Prepend(SonnetDBStorage.IngestionKeyField).Select(c => $"\"{c}\""));
        var sql = FormattableString.Invariant($"SELECT time, {projection} FROM \"{prefix}_{point.DeviceId:N}\" WHERE time >= {time} AND time < {time + 1} AND \"{SonnetDBStorage.IngestionKeyField}\" = '{point.IngestionKey}' LIMIT 2");
        var rows = await SelectAsync(client, path, sql, ["time", SonnetDBStorage.IngestionKeyField, .. columns], token);
        if (rows.Length != 1 || rows[0][0].GetInt64() != time || rows[0][1].GetString() != point.IngestionKey)
            return false;
        for (int i = 0; i < fields.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var field = fields[i];
            var value = rows[0][i + 2];
            object stored = value.ValueKind switch
            {
                JsonValueKind.Number when field.Type != DataType.Double && value.TryGetInt64(out long n) => n,
                JsonValueKind.Number => value.GetDouble(),
                JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                JsonValueKind.String => value.GetString()!,
                _ => throw new InvalidDataException()
            };
            if (!SonnetDBStorage.MatchesStoredField(field, point.MsgBody[field.KeyName], stored))
                return false;
        }
        return true;
    }

    /// <summary>仅接受完整且有界的只读结果流，拒绝截断、附加结果和缺失尾帧。</summary>
    private static async Task<JsonElement[][]> SelectAsync(HttpClient client, string path, string sql,
        string[] columns, CancellationToken token, int maxRows = 2)
    {
        var lines = (await PostAsync(client, path, new { sql }, token)).Split('\n', maxRows + 3, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2 || lines.Length > maxRows + 2)
            throw new InvalidDataException();
        using var meta = JsonDocument.Parse(lines[0]);
        using var end = JsonDocument.Parse(lines[^1]);
        var tail = end.RootElement;
        if (meta.RootElement.GetProperty("type").GetString() != "meta"
            || !meta.RootElement.GetProperty("columns").EnumerateArray().Select(x => x.GetString()).SequenceEqual(columns)
            || tail.GetProperty("type").GetString() != "end" || tail.GetProperty("rowCount").GetInt64() != lines.Length - 2
            || tail.GetProperty("recordsAffected").GetInt64() != -1
            || (tail.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean()))
            throw new InvalidDataException();
        var rows = lines[1..^1].Select(line => JsonSerializer.Deserialize<JsonElement[]>(line)
            ?? throw new InvalidDataException()).ToArray();
        return rows.All(r => r.Length == columns.Length) ? rows : throw new InvalidDataException();
    }

    /// <summary>每个只读请求只发送一次，共享整体时限，重定向与非成功返回均中止。</summary>
    private static async Task<string> PostAsync(HttpClient client, string path, object body, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(path, body, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidDataException();
        return await response.Content.ReadAsStringAsync(token);
    }
}
