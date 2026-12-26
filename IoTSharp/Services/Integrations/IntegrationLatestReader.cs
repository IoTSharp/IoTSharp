#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;

namespace IoTSharp.Services.Integrations;

/// <summary>属性和遥测分别保持原键大小写。缺测字段不写入字典。</summary>
public sealed record IntegrationDeviceLatest(Guid DeviceId, Dictionary<string, object?> Attributes,
    Dictionary<string, IntegrationTelemetryValue> Telemetry);

/// <summary>单个测点最后一次有值的时间，统一使用 UTC。</summary>
public sealed record IntegrationTelemetryValue(object? Value, DateTime Timestamp);

/// <summary>按平台已授权的设备页批量读取最新值，不回查历史表或将单设备接口并发放大。</summary>
public sealed class IntegrationLatestReader(ApplicationDbContext context, IStorage storage)
{
    /// <summary>只接受调用方已按租户、客户和删除标记筛选的设备，按传入页顺序返回，未上报的设备保留空对象。</summary>
    public Task<IReadOnlyList<IntegrationDeviceLatest>> ReadAsync(Guid[] deviceIds, string[] attributeKeys,
        string[] telemetryKeys, CancellationToken token) => ReadCore(deviceIds, attributeKeys, telemetryKeys, false, token);

    /// <summary>名单端点固定测点，不向通用第三方客户端扩大白名单。</summary>
    internal Task<IReadOnlyList<IntegrationDeviceLatest>> ReadListVersions(Guid[] ids, CancellationToken ct) =>
        ReadCore(ids, ["Id"], ["cpuheadinfo", "obuheadinfo"], true, ct);

    private async Task<IReadOnlyList<IntegrationDeviceLatest>> ReadCore(Guid[] deviceIds, string[] attributeKeys,
        string[] telemetryKeys, bool listVersions, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (deviceIds.Length > 200 || deviceIds.Contains(Guid.Empty)
            || attributeKeys.Length > 5 || telemetryKeys.Length > 2
            || attributeKeys.Any(key => key is not ("Id" or "plazaId" or "laneNo" or "stationId" or "laneId"))
            || !listVersions && telemetryKeys.Any(key => key is not ("version" or "Id")))
            throw new ArgumentException("设备批量读取超出授权范围。");
        if (deviceIds.Length == 0)
            return [];

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var page = deviceIds.Select(id => new IntegrationDeviceLatest(id, new(StringComparer.Ordinal),
            new(StringComparer.Ordinal))).ToArray();
        var byId = page.ToDictionary(item => item.DeviceId);

        if (attributeKeys.Length != 0)
        {
            var rows = await context.AttributeLatest.AsNoTracking()
                .Where(row => deviceIds.Contains(row.DeviceId) && attributeKeys.Contains(row.KeyName))
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                // 有些数据库采用大小写不敏感排序，返回前再做精确核对。
                if (attributeKeys.Contains(row.KeyName, StringComparer.Ordinal)
                    && ExposedValue(row.KeyName, ReadValue(row)) is { } value)
                    byId[row.DeviceId].Attributes[row.KeyName] = value;
            }
        }

        if (telemetryKeys.Length == 0)
            return page;

        if (storage is SonnetDBStorage sonnet)
        {
            var points = await sonnet.ReadLatestPageAsync(deviceIds, telemetryKeys, ct);
            foreach (var (id, key, value, timestamp) in points)
                AddTelemetry(id, key, value, timestamp);
        }
        else if (storage is EFStorage or ShardingStorage)
        {
            var rows = await context.TelemetryLatest.AsNoTracking()
                .Where(row => deviceIds.Contains(row.DeviceId) && telemetryKeys.Contains(row.KeyName))
                .ToListAsync(ct);
            foreach (var row in rows)
                AddTelemetry(row.DeviceId, row.KeyName, ReadValue(row), row.DateTime);
        }
        else
        {
            throw new NotSupportedException("此遥测存储尚未支持第三方批量读取。");
        }
        return page;

        void AddTelemetry(Guid id, string key, object? raw, DateTime timestamp)
        {
            ct.ThrowIfCancellationRequested();
            if (!telemetryKeys.Contains(key, StringComparer.Ordinal) || ExposedValue(key, raw) is not { } value)
                return;
            var utc = timestamp.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc) : timestamp.ToUniversalTime();
            byId[id].Telemetry[key] = new(value, utc);
        }
    }

    /// <summary>区分测点实际日期值和记录上报时间。</summary>
    private static object? ReadValue(DataStorage row)
        => row.Type == DataType.DateTime ? row.Value_DateTime : row.ToObject();

    /// <summary>沿用设备属性的嵌套凭据过滤策略，并避免把二进制和超大内容当作标识字段返回。</summary>
    private static object? ExposedValue(string key, object? value)
        => value is null or byte[] or string { Length: > 4096 } ? null : AttributeExposurePolicy.FilterValue(key, value);
}
