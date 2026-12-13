using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using DataType = IoTSharp.Contracts.DataType;

namespace IoTSharp.GraphQL;

/// <summary>读取当前租户和客户的管理数据，并投影为 GraphQL 查询模型。</summary>
internal sealed class ManagementQueries(ApplicationDbContext db, IHttpContextAccessor http)
{
    private static readonly string[] ActivityKeys =
    [
        Constants._Active, Constants._Connected, Constants._LastActivityDateTime,
        Constants._LastConnectDateTime, Constants._LastDisconnectDateTime
    ];

    /// <summary>返回产品能力模板的分页摘要。</summary>
    internal Task<ManagementPage<ProductItem>> ProductsAsync(PageRequest page, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var products = ScopedProducts(tenant, customer)
            .OrderBy(product => product.Name).ThenBy(product => product.Id)
            .Select(product => new ProductItem(product.Id, product.Name, product.Description));

        return ReadPageAsync(products, page, cancellationToken);
    }

    /// <summary>返回资产的分页摘要。</summary>
    internal Task<ManagementPage<AssetItem>> AssetsAsync(PageRequest page, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var assets = ScopedAssets(tenant, customer)
            .OrderBy(asset => asset.Name).ThenBy(asset => asset.Id)
            .Select(asset => new AssetItem(asset.Id, asset.Name, asset.AssetType, asset.Description));

        return ReadPageAsync(assets, page, cancellationToken);
    }

    /// <summary>分页读取设备，并批量补充当前页的连接与活动状态。</summary>
    internal async Task<ManagementPage<DeviceItem>> DevicesAsync(
        PageRequest page, string name, bool onlyConnected, bool onlyActive,
        Guid? productId, Guid? assetId, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var devices = ScopedDevices(tenant, customer);
        var products = ScopedProducts(tenant, customer);
        var gateways = devices.Where(device => device.DeviceType == DeviceType.Gateway);
        if (!string.IsNullOrWhiteSpace(name))
        {
            var search = name.Trim();
            devices = Guid.TryParse(search, out var id)
                ? devices.Where(device => device.Id == id)
                : devices.Where(device => device.Name.Contains(search));
        }

        if (productId.HasValue)
        {
            devices = devices.Where(device => products.Any(product =>
                product.Id == productId.Value && product.Id == EF.Property<Guid?>(device, "ProductId")));
        }

        if (assetId.HasValue)
        {
            var assets = ScopedAssets(tenant, customer);
            devices = devices.Where(device => assets.Any(asset => asset.Id == assetId.Value
                && asset.OwnedAssets.Any(relation => relation.DeviceId == device.Id)));
        }

        var latest = db.AttributeLatest.AsNoTracking().Where(attribute => attribute.Catalog == DataCatalog.AttributeLatest
            && attribute.DataSide == DataSide.ServerSide);
        if (onlyConnected)
        {
            devices = devices.Where(device => latest.Any(attribute => attribute.DeviceId == device.Id
                && attribute.KeyName == Constants._Connected && attribute.Value_Boolean == true));
        }

        if (onlyActive)
        {
            devices = devices.Where(device => latest.Any(attribute => attribute.DeviceId == device.Id
                && attribute.KeyName == Constants._Active && attribute.Value_Boolean == true));
        }

        var query = devices.OrderBy(device => device.Name).ThenBy(device => device.Id)
            .Select(device => new DeviceItem(device.Id, device.Name, device.DeviceType,
                products.Where(product => product.Id == EF.Property<Guid?>(device, "ProductId"))
                    .Select(product => (Guid?)product.Id).FirstOrDefault(),
                gateways.Where(gateway => gateway.Id == EF.Property<Guid?>(device, "OwnerId"))
                    .Select(gateway => (Guid?)gateway.Id).FirstOrDefault(),
                device.Timeout));
        var result = await ReadPageAsync(query, page, cancellationToken);
        if (result.Items.Count == 0)
        {
            return result;
        }

        var deviceIds = result.Items.Select(device => device.Id).ToArray();
        var activity = await latest.Where(attribute => deviceIds.Contains(attribute.DeviceId)
                && ActivityKeys.Contains(attribute.KeyName))
            .Select(attribute => new { attribute.DeviceId, attribute.KeyName,
                attribute.Value_Boolean, attribute.Value_DateTime, attribute.DateTime })
            .ToListAsync(cancellationToken);
        var byDevice = activity.ToLookup(attribute => (attribute.DeviceId, attribute.KeyName));

        foreach (var device in result.Items)
        {
            var active = byDevice[(device.Id, Constants._Active)].OrderByDescending(item => item.DateTime).FirstOrDefault();
            var connected = byDevice[(device.Id, Constants._Connected)].OrderByDescending(item => item.DateTime).FirstOrDefault();
            device.Active = active?.Value_Boolean;
            device.Connected = connected?.Value_Boolean;
            device.ActiveObservedAtDateTime = active?.DateTime;
            device.ConnectedObservedAtDateTime = connected?.DateTime;
            device.LastActivityDateTime = byDevice[(device.Id, Constants._LastActivityDateTime)]
                .OrderByDescending(item => item.DateTime).FirstOrDefault()?.Value_DateTime;
            device.LastConnectDateTime = byDevice[(device.Id, Constants._LastConnectDateTime)]
                .OrderByDescending(item => item.DateTime).FirstOrDefault()?.Value_DateTime;
            device.LastDisconnectDateTime = byDevice[(device.Id, Constants._LastDisconnectDateTime)]
                .OrderByDescending(item => item.DateTime).FirstOrDefault()?.Value_DateTime;
            var online = DeviceOnlineState.Evaluate(
                device.Active,
                device.Connected,
                device.LastActivityDateTime,
                device.LastConnectDateTime,
                device.LastDisconnectDateTime,
                device.Timeout,
                DateTime.UtcNow);
            device.Online = online.Online;
            device.OnlineReason = online.Reason;
            device.OnlineObservedAtDateTime = online.ObservedAtDateTime;
        }

        return result;
    }

    /// <summary>分页读取已登记的 EdgeNode，以及它关联的 Gateway ID。</summary>
    internal Task<ManagementPage<EdgeNodeItem>> EdgeNodesAsync(PageRequest page, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var nodes = db.EdgeNodes.AsNoTracking().Where(node => !node.Deleted && node.TenantId == tenant
                && node.CustomerId == customer && !node.Gateway.Deleted && node.Gateway.DeviceType == DeviceType.Gateway
                && node.Gateway.TenantId == tenant && node.Gateway.CustomerId == customer)
            .OrderBy(node => node.Name).ThenBy(node => node.Id)
            .Select(node => new EdgeNodeItem(node.Id, node.GatewayId, node.Name, node.RuntimeType,
                node.Version, node.Status, node.Healthy, node.LastHeartbeatDateTime));

        return ReadPageAsync(nodes, page, cancellationToken);
    }

    /// <summary>分页读取发布计划和任务计数，按最近更新时间排序。</summary>
    internal Task<ManagementPage<ReleasePlanItem>> ReleasePlansAsync(PageRequest page, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var releasePlans = db.ReleasePlans.AsNoTracking().Where(plan => !plan.Deleted
                && plan.TenantId == tenant && plan.CustomerId == customer)
            .OrderByDescending(plan => plan.UpdatedAt).ThenBy(plan => plan.Id)
            .Select(plan => new ReleasePlanItem(plan.Id, plan.Name, plan.PlanType, plan.Status,
                plan.TotalTaskCount, plan.SucceededTaskCount, plan.FailedTaskCount, plan.UpdatedAt));

        return ReadPageAsync(releasePlans, page, cancellationToken);
    }

    /// <summary>批量读取指定设备的最新属性，按设备 ID 分组并过滤敏感键。</summary>
    internal async Task<ILookup<Guid, LatestAttribute>> AttributesAsync(
        IEnumerable<Guid> ids, string[] keys, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var deviceIds = ids.Distinct().ToArray();
        var visibleKeys = keys.Where(key => !AttributeExposurePolicy.IsSensitiveKey(key)).ToHashSet(StringComparer.Ordinal);
        if (deviceIds.Length == 0 || visibleKeys.Count == 0)
        {
            return Array.Empty<(Guid DeviceId, LatestAttribute Attribute)>()
                .ToLookup(item => item.DeviceId, item => item.Attribute);
        }

        var requestedKeys = visibleKeys.ToArray();
        var scopedIds = ScopedDevices(tenant, customer).Where(device => deviceIds.Contains(device.Id)).Select(device => device.Id);
        var records = await db.AttributeLatest.AsNoTracking().Where(attribute => attribute.Catalog == DataCatalog.AttributeLatest
                && scopedIds.Contains(attribute.DeviceId) && requestedKeys.Contains(attribute.KeyName))
            .Select(attribute => new AttributeLatest
            {
                DeviceId = attribute.DeviceId,
                KeyName = attribute.KeyName,
                Type = attribute.Type,
                DataSide = attribute.DataSide,
                DateTime = attribute.DateTime,
                Value_Boolean = attribute.Value_Boolean,
                Value_DateTime = attribute.Value_DateTime,
                Value_Long = attribute.Value_Long,
                Value_Double = attribute.Value_Double,
                Value_String = attribute.Value_String,
                Value_Json = attribute.Value_Json,
                Value_XML = attribute.Value_XML
            })
            .ToListAsync(cancellationToken);

        return records.Where(attribute => visibleKeys.Contains(attribute.KeyName))
            .OrderBy(attribute => attribute.KeyName, StringComparer.Ordinal).ThenBy(attribute => attribute.DataSide)
            .ToLookup(attribute => attribute.DeviceId, attribute => new LatestAttribute(attribute.KeyName,
                attribute.DataSide, attribute.Type, attribute.DateTime, FormatAttributeValue(attribute)));
    }

    /// <summary>按设备汇总激活状态的告警，未应答计数仅包含尚未清除的告警。</summary>
    internal async Task<IDictionary<Guid, AlarmSummary>> AlarmsAsync(
        IEnumerable<Guid> ids, CancellationToken cancellationToken)
    {
        var (tenant, customer) = GetScope();
        var deviceIds = ids.Distinct().ToArray();
        if (deviceIds.Length == 0)
        {
            return new Dictionary<Guid, AlarmSummary>();
        }

        var devices = ScopedDevices(tenant, customer);
        var summaries = await db.Alarms.AsNoTracking().Where(alarm => alarm.Tenant.Id == tenant
                && alarm.Customer.Id == customer && deviceIds.Contains(alarm.OriginatorId)
                && (alarm.AlarmStatus == AlarmStatus.Active_UnAck || alarm.AlarmStatus == AlarmStatus.Active_Ack)
                && devices.Any(device => device.Id == alarm.OriginatorId && (alarm.OriginatorType == OriginatorType.Device
                    || (alarm.OriginatorType == OriginatorType.Gateway && device.DeviceType == DeviceType.Gateway))))
            .GroupBy(alarm => alarm.OriginatorId)
            .Select(group => new { DeviceId = group.Key, Active = group.Count(),
                Unacknowledged = group.Sum(alarm => alarm.AlarmStatus == AlarmStatus.Active_UnAck ? 1 : 0) })
            .ToDictionaryAsync(group => group.DeviceId, group => new AlarmSummary(group.Active, group.Unacknowledged), cancellationToken);

        return summaries;
    }

    private IQueryable<Device> ScopedDevices(Guid tenant, Guid customer) => db.Device.AsNoTracking()
        .Where(device => !device.Deleted && device.TenantId == tenant && device.CustomerId == customer);

    private IQueryable<Product> ScopedProducts(Guid tenant, Guid customer) => db.Products.AsNoTracking()
        .Where(product => !product.Deleted && product.Tenant.Id == tenant && product.Customer.Id == customer);

    private IQueryable<Asset> ScopedAssets(Guid tenant, Guid customer) => db.Assets.AsNoTracking()
        .Where(asset => !asset.Deleted && asset.Tenant.Id == tenant && asset.Customer.Id == customer);

    private (Guid Tenant, Guid Customer) GetScope()
    {
        var user = http.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true
            || !Guid.TryParse(user.FindFirstValue(IoTSharpClaimTypes.Tenant), out var tenant) || tenant == Guid.Empty
            || !Guid.TryParse(user.FindFirstValue(IoTSharpClaimTypes.Customer), out var customer) || customer == Guid.Empty)
        {
            throw new UnauthorizedAccessException("缺少有效的租户或客户身份。");
        }

        return (tenant, customer);
    }

    private static async Task<ManagementPage<T>> ReadPageAsync<T>(
        IQueryable<T> query, PageRequest page, CancellationToken cancellationToken)
    {
        var total = await query.CountAsync(cancellationToken);
        var items = await query.Skip(page.Offset).Take(page.First).ToListAsync(cancellationToken);
        return new ManagementPage<T>(items, total);
    }

    private static string FormatAttributeValue(AttributeLatest attribute)
    {
        var value = attribute.Type switch
        {
            DataType.Boolean => attribute.Value_Boolean is bool boolean ? (boolean ? "true" : "false") : null,
            DataType.DateTime => attribute.Value_DateTime?.ToString("O", CultureInfo.InvariantCulture),
            DataType.Long => attribute.Value_Long?.ToString(CultureInfo.InvariantCulture),
            DataType.Double => attribute.Value_Double?.ToString("R", CultureInfo.InvariantCulture),
            DataType.String => attribute.Value_String,
            DataType.Json => attribute.Value_Json,
            DataType.XML => attribute.Value_XML,
            _ => null
        };

        var filtered = AttributeExposurePolicy.FilterValue(attribute.KeyName, value);
        return filtered is null ? null : filtered as string ?? value;
    }
}
