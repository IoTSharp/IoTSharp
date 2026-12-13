using System;
using System.Text.Json.Serialization;

namespace IoTSharp.Contracts;

/// <summary>
/// 在线状态判定的依据。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeviceOnlineReason
{
    /// <summary>没有足够的有效观测。</summary>
    Unknown = 0,

    /// <summary>当前持久连接有效。</summary>
    PersistentConnection = 1,

    /// <summary>请求型接入在活动超时窗口内收到有效活动。</summary>
    RecentActivity = 2,

    /// <summary>持久连接已经断开。</summary>
    Disconnected = 3,

    /// <summary>最近活动已经超过设备超时时间。</summary>
    ActivityTimeout = 4
}

/// <summary>
/// 根据连接观测和最近活动推导设备在线状态。
/// </summary>
public sealed record DeviceOnlineState(
    bool? Online,
    DeviceOnlineReason Reason,
    DateTime? ObservedAtDateTime)
{
    /// <summary>
    /// 按设备接入证据计算在线状态。
    /// </summary>
    /// <param name="active">平台维护的活动状态。</param>
    /// <param name="connected">平台维护的连接状态。</param>
    /// <param name="lastActivityDateTime">最近一次有效活动时间。</param>
    /// <param name="lastConnectDateTime">最近一次连接时间。</param>
    /// <param name="lastDisconnectDateTime">最近一次断开时间。</param>
    /// <param name="timeoutSeconds">活动超时时间，单位为秒。</param>
    /// <param name="utcNow">用于计算窗口的当前 UTC 时间。</param>
    /// <returns>在线结论、判定依据和对应观测时间。</returns>
    public static DeviceOnlineState Evaluate(
        bool? active,
        bool? connected,
        DateTime? lastActivityDateTime,
        DateTime? lastConnectDateTime,
        DateTime? lastDisconnectDateTime,
        int timeoutSeconds,
        DateTime utcNow)
    {
        if (connected == true)
        {
            return new(true, DeviceOnlineReason.PersistentConnection, lastConnectDateTime);
        }

        var hasConnectionObservation = lastConnectDateTime.HasValue || lastDisconnectDateTime.HasValue;
        if (connected == false && hasConnectionObservation)
        {
            return new(false, DeviceOnlineReason.Disconnected, lastDisconnectDateTime ?? lastConnectDateTime);
        }

        if (lastActivityDateTime is { } lastActivity
            && IsWithinActivityWindow(lastActivity, timeoutSeconds, utcNow))
        {
            return new(true, DeviceOnlineReason.RecentActivity, lastActivity);
        }

        if (lastActivityDateTime.HasValue)
        {
            return new(false, DeviceOnlineReason.ActivityTimeout, lastActivityDateTime);
        }

        if (active == false)
        {
            return new(false, DeviceOnlineReason.ActivityTimeout, null);
        }

        return new(null, DeviceOnlineReason.Unknown, null);
    }

    private static bool IsWithinActivityWindow(DateTime lastActivity, int timeoutSeconds, DateTime utcNow)
    {
        if (timeoutSeconds <= 0 || lastActivity > utcNow)
        {
            return false;
        }

        return utcNow - lastActivity <= TimeSpan.FromSeconds(timeoutSeconds);
    }
}
