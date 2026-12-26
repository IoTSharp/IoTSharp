using System.Data.Common;
using SonnetDB.Data;

namespace IoTSharp.Storage;

public partial class SonnetDBStorage
{
    /// <summary>
    /// 按页批量读取指定设备的稀疏遥测。沿用 5.2 的 SQL 通道和多结果协议，不要求服务端提供新 REST 接口。
    /// 每个查询只投影一个字段及时间，使单序列测量可使用最新点索引，避免按首列时间轴丢掉稀疏字段。
    /// </summary>
    internal async Task<IReadOnlyList<(Guid DeviceId, string Key, object Value, DateTime Timestamp)>> ReadLatestPageAsync(
        Guid[] deviceIds, string[] keys, CancellationToken cancellationToken)
    {
        if (deviceIds.Length > 200 || keys.Length > 2 || (!keys.SequenceEqual(["cpuheadinfo", "obuheadinfo"]) && keys.Any(key => key is not ("version" or "Id"))))
            throw new ArgumentException("遥测页超出查询范围。");
        if (deviceIds.Length == 0 || keys.Length == 0)
            return [];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        await using var connection = new SndbConnection(_connectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var requested = deviceIds.ToDictionary(GetMeasurement, id => id, StringComparer.Ordinal);
        var result = new List<(Guid, string, object, DateTime)>(deviceIds.Length * keys.Length);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var fields = await ReadPageFieldsAsync(connection, requested.Keys, keys, token).ConfigureAwait(false);
                var statements = fields.SelectMany(pair => pair.Value.Select(field =>
                {
                    var sql = $"SELECT time, {QuoteIdentifier(field)} FROM {QuoteIdentifier(pair.Key)} ORDER BY time DESC LIMIT 1";
                    return (Sql: sql, Device: requested[pair.Key], Measurement: pair.Key, Field: field);
                })).ToArray();
                await ReadPageResultsAsync(connection, statements, item => item.Sql, async (item, reader) =>
                {
                    if (!await reader.ReadAsync(token).ConfigureAwait(false))
                        return;
                    if (reader.FieldCount != 2 || reader.GetName(0) != "time" || reader.GetName(1) != item.Field)
                        throw new InvalidDataException("SonnetDB 最新值结果字段与请求不一致。");
                    if (!reader.IsDBNull(1))
                        result.Add((item.Device, item.Field, reader.GetValue(1), ReadTime(reader.GetValue(0))));
                    if (await reader.ReadAsync(token).ConfigureAwait(false))
                        throw new InvalidDataException("SonnetDB 最新值返回了多条记录。");
                }, token, item => item.Measurement).ConfigureAwait(false);
                return result;
            }
            catch (Exception ex) when (attempt == 0 && MissingPageMeasurement(ex))
            {
                // 旧版批量 SQL 遇到一个不存在的测量就终止整批。只对明确缺表读一次名称目录，
                // 再批量查询交集，绝不按设备逐个重试。其他错误直接返回给上层。
                result.Clear();
                var existing = await ReadExistingMeasurementsAsync(connection, requested.Keys, token).ConfigureAwait(false);
                if (existing.Count == requested.Count)
                    throw;
                foreach (var absent in requested.Keys.Except(existing, StringComparer.Ordinal).ToArray())
                {
                    requested.Remove(absent);
                    _schemas.TryRemove(absent, out _);
                }
                if (requested.Count == 0)
                    return result;
            }
        }
        throw new InvalidDataException("无法确认 SonnetDB 测量目录。");
    }

    /// <summary>复用已有测量元数据。未见过的字段可能是新增列，按批重新核实后只查询确实存在的字段。</summary>
    private async Task<Dictionary<string, string[]>> ReadPageFieldsAsync(SndbConnection connection,
        IEnumerable<string> measurements, string[] keys, CancellationToken token)
    {
        var fields = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var name in measurements)
        {
            if (TryGetCachedSchema(name, out var schema) && keys.All(schema.Fields.ContainsKey))
                fields.Add(name, keys);
            else
                missing.Add(name);
        }
        await ReadPageResultsAsync(connection, missing, name => $"DESCRIBE MEASUREMENT {QuoteIdentifier(name)}",
            async (name, reader) =>
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; await reader.ReadAsync(token).ConfigureAwait(false); i++)
                {
                    if (i >= 4096)
                        throw new InvalidDataException("SonnetDB 测量列数超出批量读取上限。");
                    if (string.Equals(reader.GetString(reader.GetOrdinal("column_type")), "field", StringComparison.OrdinalIgnoreCase))
                    {
                        var column = reader.GetString(reader.GetOrdinal("column_name"));
                        if (keys.Contains(column, StringComparer.Ordinal))
                            found.Add(column);
                    }
                }
                fields.Add(name, keys.Where(found.Contains).ToArray());
            }, token).ConfigureAwait(false);
        return fields;
    }

    /// <summary>按旧版远程驱动的 128 语句上限分组。嵌入式驱动的元数据语句仅在本地单独执行。</summary>
    private static async Task ReadPageResultsAsync<T>(SndbConnection connection, IEnumerable<T> queries,
        Func<T, string> sql, Func<T, DbDataReader, Task> receive, CancellationToken token,
        Func<T, string>? measurement = null)
    {
        // 5.2 驱动把纯 SELECT 脚本拆成多次远程请求。让已授权的首表 DESCRIBE 先行，
        // 混合只读脚本才会通过 /sql/batch 整批发送，同时核实首表仍存在。
        var remote = connection.ProviderMode == SndbProviderMode.Remote;
        var size = remote ? (measurement is null ? 128 : 127) : 1;
        foreach (var group in queries.Chunk(size))
        {
            token.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            var verify = remote && measurement is not null && group.Length > 1;
            var statements = group.Select(sql);
            if (verify)
                statements = statements.Prepend($"DESCRIBE MEASUREMENT {QuoteIdentifier(measurement!(group[0]))}");
            command.CommandText = string.Join(";\n", statements);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (verify)
            {
                for (var count = 0; await reader.ReadAsync(token).ConfigureAwait(false); count++)
                {
                    if (count >= 4096)
                        throw new InvalidDataException("SonnetDB 测量列数超出批量读取上限。");
                }
                EnsureComplete(reader);
            }
            for (var i = 0; i < group.Length; i++)
            {
                if ((i > 0 || verify) && !await reader.NextResultAsync(token).ConfigureAwait(false))
                    throw new InvalidDataException("SonnetDB 批量读取缺少结果。");
                await receive(group[i], reader).ConfigureAwait(false);
                EnsureComplete(reader);
            }
            if (await reader.NextResultAsync(token).ConfigureAwait(false))
                throw new InvalidDataException("SonnetDB 批量读取返回了多余的结果。");
        }
    }

    /// <summary>只保留当前页涉及的测量名，不读取或返回其他设备的任何测点。</summary>
    private static async Task<HashSet<string>> ReadExistingMeasurementsAsync(SndbConnection connection,
        IEnumerable<string> names, CancellationToken token)
    {
        var targets = names.ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SHOW MEASUREMENTS";
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        for (var i = 0; await reader.ReadAsync(token).ConfigureAwait(false); i++)
        {
            if (i >= 65536)
                throw new InvalidDataException("SonnetDB 测量目录超出降级读取上限。");
            var name = reader.GetString(reader.GetOrdinal("name"));
            if (targets.Contains(name))
                found.Add(name);
        }
        EnsureComplete(reader);
        return found;
    }

    /// <summary>服务端截断时不能用部分目录判断设备未上报，也不能将半页数据当作成功。</summary>
    private static void EnsureComplete(DbDataReader reader)
    {
        if (reader is SndbDataReader { Truncated: true })
            throw new InvalidDataException("SonnetDB 批量读取结果被截断。");
    }

    private static bool MissingPageMeasurement(Exception error) => error switch
    {
        SndbServerException server => IsMissingMeasurement(server),
        InvalidOperationException local => local.Message.Contains("measurement", StringComparison.OrdinalIgnoreCase)
            && (local.Message.Contains("不存在", StringComparison.Ordinal)
                || local.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)),
        _ => false
    };
}
