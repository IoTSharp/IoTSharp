using IoTSharp.Contracts;
using System;
using Xunit;

namespace IoTSharp.Test.Devices.Health;

/// <summary>
/// 验证统一业务在线状态的接入方式和活动窗口规则。
/// </summary>
public sealed class DeviceOnlineStateTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ConnectedSessionTakesPrecedenceOverActivity()
    {
        var result = DeviceOnlineState.Evaluate(
            active: false,
            connected: true,
            lastActivityDateTime: Now.AddHours(-1),
            lastConnectDateTime: Now.AddMinutes(-1),
            lastDisconnectDateTime: null,
            timeoutSeconds: 900,
            utcNow: Now);

        Assert.True(result.Online);
        Assert.Equal(DeviceOnlineReason.PersistentConnection, result.Reason);
    }

    [Fact]
    public void DisconnectedPersistentSessionDoesNotUseRecentActivity()
    {
        var result = DeviceOnlineState.Evaluate(
            active: true,
            connected: false,
            lastActivityDateTime: Now.AddMinutes(-2),
            lastConnectDateTime: Now.AddMinutes(-10),
            lastDisconnectDateTime: Now.AddMinutes(-1),
            timeoutSeconds: 900,
            utcNow: Now);

        Assert.False(result.Online);
        Assert.Equal(DeviceOnlineReason.Disconnected, result.Reason);
    }

    [Fact]
    public void RequestActivityWithoutConnectionObservationIsOnline()
    {
        var result = DeviceOnlineState.Evaluate(
            active: true,
            connected: false,
            lastActivityDateTime: Now.AddMinutes(-5),
            lastConnectDateTime: null,
            lastDisconnectDateTime: null,
            timeoutSeconds: 900,
            utcNow: Now);

        Assert.True(result.Online);
        Assert.Equal(DeviceOnlineReason.RecentActivity, result.Reason);
    }

    [Fact]
    public void RequestActivityOutsideTimeoutIsOffline()
    {
        var result = DeviceOnlineState.Evaluate(
            active: true,
            connected: null,
            lastActivityDateTime: Now.AddMinutes(-16),
            lastConnectDateTime: null,
            lastDisconnectDateTime: null,
            timeoutSeconds: 900,
            utcNow: Now);

        Assert.False(result.Online);
        Assert.Equal(DeviceOnlineReason.ActivityTimeout, result.Reason);
    }
}
