#nullable enable

using System;
using IoTSharp.Extensions;
using Xunit;

namespace IoTSharp.Test.Dashboard;

/// <summary>验证首页在线快照的缓存新鲜度不会由缓存命中本身伪造。</summary>
public sealed class HomeKanbanFreshnessTests
{
    /// <summary>读取时间在五分钟内时，在线快照保持 fresh。</summary>
    [Fact]
    public void RecentSnapshot_IsFresh()
    {
        var now = new DateTime(2026, 12, 12, 5, 0, 0, DateTimeKind.Utc);

        Assert.Equal("fresh", CachingExtension.GetOnlineSnapshotFreshness(now.AddMinutes(-5), now));
    }

    /// <summary>超过缓存窗口但仍在可回退窗口内时，在线快照标记为 stale。</summary>
    [Fact]
    public void OlderSnapshot_IsStale()
    {
        var now = new DateTime(2026, 12, 12, 5, 0, 0, DateTimeKind.Utc);

        Assert.Equal("stale", CachingExtension.GetOnlineSnapshotFreshness(now.AddMinutes(-6), now));
    }

    /// <summary>缺少读取时间、未来时间和超过回退窗口的快照保持 unknown。</summary>
    [Fact]
    public void MissingOrUnusableTimestamp_IsUnknown()
    {
        var now = new DateTime(2026, 12, 12, 5, 0, 0, DateTimeKind.Utc);

        Assert.Equal("unknown", CachingExtension.GetOnlineSnapshotFreshness(null, now));
        Assert.Equal("unknown", CachingExtension.GetOnlineSnapshotFreshness(now.AddSeconds(1), now));
        Assert.Equal("unknown", CachingExtension.GetOnlineSnapshotFreshness(now.AddHours(-1).AddSeconds(-1), now));
        Assert.Equal("fresh", CachingExtension.GetOnlineSnapshotFreshness(
            DateTime.SpecifyKind(now.AddMinutes(-1), DateTimeKind.Unspecified), now));
    }
}
