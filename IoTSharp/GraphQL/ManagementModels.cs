using IoTSharp.Contracts;
using System;
using System.Collections.Generic;

namespace IoTSharp.GraphQL;

internal sealed record PageRequest(int Offset, int First);
internal sealed record ManagementPage<T>(IReadOnlyList<T> Items, int TotalCount);

internal sealed record ProductItem(Guid Id, string Name, string Description);
internal sealed record AssetItem(Guid Id, string Name, string AssetType, string Description);
internal sealed record DeviceItem(Guid Id, string Name, DeviceType DeviceType, Guid? ProductId, Guid? GatewayId, int Timeout)
{
    public bool? Active { get; set; }
    public bool? Connected { get; set; }
    /// <summary>服务端活跃状态快照的源时间。</summary>
    public DateTime? ActiveObservedAtDateTime { get; set; }
    /// <summary>服务端连接状态快照的源时间。</summary>
    public DateTime? ConnectedObservedAtDateTime { get; set; }
    public DateTime? LastActivityDateTime { get; set; }
    public DateTime? LastConnectDateTime { get; set; }
    public DateTime? LastDisconnectDateTime { get; set; }
    /// <summary>按接入方式和活动窗口推导的业务在线状态。</summary>
    public bool? Online { get; set; }
    /// <summary>业务在线状态的判定依据。</summary>
    public DeviceOnlineReason OnlineReason { get; set; }
    /// <summary>业务在线状态对应的观测时间。</summary>
    public DateTime? OnlineObservedAtDateTime { get; set; }
}

internal sealed record EdgeNodeItem(Guid Id, Guid GatewayId, string Name, string RuntimeType,
    string Version, string Status, bool? Healthy, DateTime? LastHeartbeatDateTime);

internal sealed record ReleasePlanItem(Guid Id, string Name, ReleasePlanType PlanType, ReleasePlanStatus Status,
    int TotalTaskCount, int SucceededTaskCount, int FailedTaskCount, DateTime UpdatedAt);

internal sealed record LatestAttribute(string Key, DataSide DataSide, DataType DataType, DateTime DateTime, string Value);
internal sealed record AlarmSummary(int ActiveCount, int UnacknowledgedCount);
