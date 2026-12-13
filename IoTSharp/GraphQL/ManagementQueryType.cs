using GraphQL;
using GraphQL.Builders;
using GraphQL.DataLoader;
using GraphQL.Types;
using GraphQL.Validation.Complexity;
using IoTSharp.Contracts;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace IoTSharp.GraphQL;

internal sealed class ManagementQueryType : ObjectGraphType
{
    public ManagementQueryType()
    {
        Name = "Query";
        Page<ProductType, ProductItem>("products")
            .ResolveAsync(context => Queries(context).ProductsAsync(ReadPage(context), context.CancellationToken));
        Page<AssetType, AssetItem>("assets")
            .ResolveAsync(context => Queries(context).AssetsAsync(ReadPage(context), context.CancellationToken));
        Page<DeviceItemType, DeviceItem>("devices")
            .Argument<StringGraphType>("name")
            .Argument<BooleanGraphType>("onlyActive")
            .Argument<BooleanGraphType>("onlyConnected")
            .Argument<IdGraphType>("productId")
            .Argument<IdGraphType>("assetId")
            .ResolveAsync(context => Queries(context).DevicesAsync(
                ReadPage(context),
                context.GetArgument<string>("name")?.Trim(),
                context.GetArgument<bool>("onlyConnected"),
                context.GetArgument<bool>("onlyActive"),
                ReadId(context, "productId"),
                ReadId(context, "assetId"),
                context.CancellationToken));
        Page<EdgeNodeType, EdgeNodeItem>("edgeNodes")
            .ResolveAsync(context => Queries(context).EdgeNodesAsync(ReadPage(context), context.CancellationToken));
        Page<ReleasePlanTypeGraph, ReleasePlanItem>("releasePlans")
            .ResolveAsync(context => Queries(context).ReleasePlansAsync(ReadPage(context), context.CancellationToken));
    }

    private FieldBuilder<object, ManagementPage<T>> Page<TGraph, T>(string name) where TGraph : IGraphType =>
        Field<ManagementPageType<TGraph, T>, ManagementPage<T>>(name)
            .Argument<IntGraphType>("offset", "从零开始的记录偏移量。", argument => argument.DefaultValue = 0)
            .Argument<IntGraphType>("first", "返回条数，取值 1–100，默认 20。",
                argument => argument.DefaultValue = 20)
            .WithComplexityImpact(fieldImpact: 30, childImpactMultiplier: 1);

    private static PageRequest ReadPage(IResolveFieldContext context)
    {
        var offset = context.GetArgument("offset", 0);
        var first = context.GetArgument("first", 20);
        if (offset < 0 || first is < 1 or > 100)
        {
            throw new ExecutionError("offset 必须大于等于 0，first 必须在 1 至 100 之间。");
        }

        return new PageRequest(offset, first);
    }

    private static Guid? ReadId(IResolveFieldContext context, string name)
    {
        var value = context.GetArgument<string>(name);
        if (value is null)
        {
            return null;
        }

        if (!Guid.TryParse(value, out var id))
        {
            throw new ExecutionError($"{name} 必须是有效的 GUID。");
        }

        return id;
    }

    internal static ManagementQueries Queries(IResolveFieldContext context) =>
        context.RequestServices.GetRequiredService<ManagementQueries>();
}

internal sealed class ManagementPageType<TGraph, T> : ObjectGraphType<ManagementPage<T>> where TGraph : IGraphType
{
    public ManagementPageType()
    {
        Name = typeof(T).Name.Replace("Item", "") + "Page";
        Field<NonNullGraphType<ListGraphType<NonNullGraphType<TGraph>>>>("items")
            .Resolve(context => context.Source.Items);
        Field(item => item.TotalCount);
    }
}

internal sealed class ProductType : ObjectGraphType<ProductItem>
{
    public ProductType()
    {
        Name = "Product";
        Field(x => x.Id, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.Name, nullable: true);
        Field(x => x.Description, nullable: true);
    }
}

internal sealed class AssetType : ObjectGraphType<AssetItem>
{
    public AssetType()
    {
        Name = "Asset";
        Field(x => x.Id, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.Name, nullable: true);
        Field(x => x.AssetType, nullable: true);
        Field(x => x.Description, nullable: true);
    }
}

internal sealed class DeviceItemType : ObjectGraphType<DeviceItem>
{
    public DeviceItemType()
    {
        Name = "Device";
        Field(x => x.Id, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.Name, nullable: true);
        Field(x => x.DeviceType, type: typeof(NonNullGraphType<EnumerationGraphType<DeviceType>>));
        Field(x => x.ProductId, type: typeof(IdGraphType));
        Field(x => x.GatewayId, type: typeof(IdGraphType));
        Field(x => x.Active, nullable: true);
        Field(x => x.Connected, nullable: true);
        Field(x => x.ActiveObservedAtDateTime, nullable: true)
            .Description("服务端活跃状态快照的源时间。缺少该时间时，客户端应将新鲜度显示为未知。");
        Field(x => x.ConnectedObservedAtDateTime, nullable: true)
            .Description("服务端连接状态快照的源时间。缺少该时间时，客户端应将新鲜度显示为未知。");
        Field(x => x.LastActivityDateTime, nullable: true);
        Field(x => x.LastConnectDateTime, nullable: true);
        Field(x => x.LastDisconnectDateTime, nullable: true);
        Field(x => x.Online, nullable: true)
            .Description("按接入方式和活动超时窗口推导的业务在线状态。");
        Field(x => x.OnlineReason, type: typeof(NonNullGraphType<EnumerationGraphType<DeviceOnlineReason>>));
        Field(x => x.OnlineObservedAtDateTime, nullable: true);

        Field<ListGraphType<NonNullGraphType<LatestAttributeType>>, IDataLoaderResult<IEnumerable<LatestAttribute>>>("latestAttributes")
            .Argument<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>>("keys")
            .WithComplexityImpact(fieldImpact: 20, childImpactMultiplier: 4)
            .Resolve(context =>
            {
                var keys = context.GetArgument<string[]>("keys");
                if (keys.Length is < 1 or > 20 || keys.Any(key => string.IsNullOrWhiteSpace(key) || key.Length > 128))
                {
                    throw new ExecutionError("keys 必须包含 1 至 20 个非空属性键，每个键最多 128 个字符。");
                }

                keys = keys.Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal).ToArray();
                var loaders = context.RequestServices.GetRequiredService<IDataLoaderContextAccessor>();
                var queries = ManagementQueryType.Queries(context);
                return loaders.Context.GetOrAddCollectionBatchLoader<Guid, LatestAttribute>(
                    "attribute:" + JsonSerializer.Serialize(keys),
                    (ids, cancellationToken) => queries.AttributesAsync(ids, keys, cancellationToken),
                    maxBatchSize: 100).LoadAsync(context.Source.Id);
            });

        Field<AlarmSummaryType, IDataLoaderResult<AlarmSummary>>("alarmSummary")
            .WithComplexityImpact(fieldImpact: 10, childImpactMultiplier: 1)
            .Resolve(context =>
            {
                var loaders = context.RequestServices.GetRequiredService<IDataLoaderContextAccessor>();
                var queries = ManagementQueryType.Queries(context);
                return loaders.Context.GetOrAddBatchLoader<Guid, AlarmSummary>(
                    "activeDeviceAlarms", queries.AlarmsAsync, defaultValue: new AlarmSummary(0, 0),
                    maxBatchSize: 100).LoadAsync(context.Source.Id);
            });
    }
}

internal sealed class LatestAttributeType : ObjectGraphType<LatestAttribute>
{
    public LatestAttributeType()
    {
        Name = "LatestAttribute";
        Field(x => x.Key);
        Field(x => x.DataSide, type: typeof(NonNullGraphType<EnumerationGraphType<DataSide>>));
        Field(x => x.DataType, type: typeof(NonNullGraphType<EnumerationGraphType<DataType>>));
        Field(x => x.DateTime);
        Field(x => x.Value, nullable: true).Description("属性值的文本表示，二进制值为空。");
    }
}

internal sealed class AlarmSummaryType : ObjectGraphType<AlarmSummary>
{
    public AlarmSummaryType()
    {
        Name = "AlarmSummary";
        Field(x => x.ActiveCount);
        Field(x => x.UnacknowledgedCount);
    }
}

internal sealed class EdgeNodeType : ObjectGraphType<EdgeNodeItem>
{
    public EdgeNodeType()
    {
        Name = "EdgeNode";
        Field(x => x.Id, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.GatewayId, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.Name, nullable: true);
        Field(x => x.RuntimeType, nullable: true);
        Field(x => x.Version, nullable: true);
        Field(x => x.Status, nullable: true);
        Field(x => x.Healthy, nullable: true);
        Field(x => x.LastHeartbeatDateTime, nullable: true);
    }
}

internal sealed class ReleasePlanTypeGraph : ObjectGraphType<ReleasePlanItem>
{
    public ReleasePlanTypeGraph()
    {
        Name = "ReleasePlan";
        Field(x => x.Id, type: typeof(NonNullGraphType<IdGraphType>));
        Field(x => x.Name, nullable: true);
        Field(x => x.PlanType, type: typeof(NonNullGraphType<EnumerationGraphType<ReleasePlanType>>));
        Field(x => x.Status, type: typeof(NonNullGraphType<EnumerationGraphType<ReleasePlanStatus>>));
        Field(x => x.TotalTaskCount);
        Field(x => x.SucceededTaskCount);
        Field(x => x.FailedTaskCount);
        Field(x => x.UpdatedAt);
    }
}
