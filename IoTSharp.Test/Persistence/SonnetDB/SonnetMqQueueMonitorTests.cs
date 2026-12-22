using System;
using IoTSharp.EventBus.SonnetMQ;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>用确定性时间线复核统计窗口、队首取值和告警边界。</summary>
public sealed class SonnetMqQueueMonitorTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly SonnetMqSubscription Main = new(SonnetMqEventBusTopics.TelemetryData, SonnetMqEventKinds.TelemetryData);

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(-1, 30, 30)]
    [InlineData(0, int.MaxValue, 1800)]
    [InlineData(1, 0, 3600)]
    [InlineData(int.MaxValue, 1800, 2592000)]
    public void DurationIsBounded(int hours, int seconds, int expected)
    {
        Assert.Equal(expected, SonnetMqProcessingLog.DurationSeconds(new SonnetMqEventBusOptions
        {
            ContinuousDiagnosticsHours = hours,
            ProcessingDiagnosticsSeconds = seconds
        }));
    }

    [Fact]
    public void IndependentStreamsUseRealElapsedTimeAndExactPosition()
    {
        var options = new SonnetMqEventBusOptions();
        var monitor = options.QueueMonitor;
        const long start = 9_007_199_254_740_992;
        monitor.RecordHead(Main.Topic, start, Start.AddSeconds(-100));
        var first = monitor.Observe(Main, start + 200, 300, start, Start, options, true, out _);
        Assert.Null(first.IncomingMessagesPerSecond);
        Assert.Equal(100d, first.OldestMessageAgeSeconds);
        var api = monitor.Observe(Main, start + 205, 300, start, Start.AddSeconds(2), options, false, out _);
        Assert.Null(api.AcknowledgedMessagesPerSecond);
        var second = monitor.Observe(Main, start + 205, 300, start + 10, Start.AddSeconds(2.5), options, true, out _);
        Assert.Equal(2.5d, second.WindowSeconds);
        Assert.Equal(2d, second.IncomingMessagesPerSecond);
        Assert.Equal(4d, second.AcknowledgedMessagesPerSecond);
        Assert.Equal(2d, second.NetDrainPerSecond);
        Assert.Null(second.OldestMessageAgeSeconds);
    }

    [Fact]
    public void StallWarningFiresOnceUntilProgressAndKeepsPartitionsIndependent()
    {
        var options = new SonnetMqEventBusOptions { QueueStallWarningSeconds = 60 };
        var monitor = options.QueueMonitor;
        var left = Main with { Topic = Main.Topic + ".p02.00" };
        var right = Main with { Topic = Main.Topic + ".p02.01" };
        monitor.Observe(left, 500, 100, 410, Start, options, true, out _);
        monitor.Observe(right, 500, 100, 410, Start, options, true, out _);
        var growing = monitor.Observe(left, 530, 130, 410, Start.AddSeconds(30), options, true, out bool early);
        Assert.Equal(-1d, growing.NetDrainPerSecond);
        Assert.False(early);
        var stalled = monitor.Observe(left, 560, 160, 410, Start.AddSeconds(60), options, true, out bool warn);
        Assert.True(warn);
        Assert.True(stalled.Stalled);
        Assert.Equal("p02.00", stalled.Partition);
        Assert.Equal(60d, stalled.NoProgressSeconds);
        var healthy = monitor.Observe(right, 560, 160, 560, Start.AddSeconds(60), options, true, out bool other);
        Assert.False(other);
        Assert.False(healthy.Stalled);
        Assert.Equal(0L, healthy.PendingTotal);
        monitor.Observe(left, 560, 160, 410, Start.AddSeconds(90), options, true, out bool duplicate);
        Assert.False(duplicate);
        monitor.Observe(left, 560, 160, 420, Start.AddSeconds(100), options, true, out _);
        monitor.Observe(left, 560, 160, 420, Start.AddSeconds(160), options, true, out bool again);
        Assert.True(again);
        monitor.Invalidate(left.Topic, true);
        var restarted = monitor.Observe(left, 560, 160, 420, Start.AddSeconds(220), options, true, out bool restart);
        Assert.False(restart);
        Assert.Null(restarted.WindowSeconds);
    }

    [Theory]
    [InlineData(10, 10, null)]
    [InlineData(10, 1, 8L)]
    [InlineData(10, 10, 11L)]
    [InlineData(10, 11, 8L)]
    [InlineData(10, -1, 8L)]
    public void MissingGroupOrInvalidRangeDoesNotCountAsZeroOrStall(long next, long retained, long? consumer)
    {
        var options = new SonnetMqEventBusOptions { QueueStallWarningSeconds = 30 };
        var monitor = options.QueueMonitor;
        monitor.Observe(Main, 10, 10, 8, Start, options, true, out _);
        var sample = monitor.Observe(Main, next, retained, consumer, Start.AddSeconds(60), options, true, out bool warn);
        Assert.False(warn);
        Assert.Null(sample.AcknowledgedTotal);
        Assert.Null(sample.PendingTotal);
        Assert.Null(sample.Stalled);
        Assert.Null(sample.NetDrainPerSecond);
        var recovered = monitor.Observe(Main, 10, 10, 8, Start.AddSeconds(90), options, true, out _);
        Assert.Null(recovered.WindowSeconds);
    }

    [Fact]
    public void ResetPauseOrSamplingGapDoesNotGenerateStaleAlarms()
    {
        var options = new SonnetMqEventBusOptions { QueueStallWarningSeconds = 60 };
        var monitor = options.QueueMonitor;
        monitor.Observe(Main, 500, 500, 410, Start, options, false, out _);
        var rewind = monitor.Observe(Main, 500, 500, 400, Start.AddSeconds(60), options, false, out _);
        Assert.Null(rewind.AcknowledgedMessagesPerSecond);
        var gap = monitor.Observe(Main, 500, 500, 400, Start.AddMinutes(10), options, false, out bool warn);
        Assert.False(warn);
        Assert.Equal(0d, gap.NoProgressSeconds);
        options.PauseTelemetryConsumption = true;
        var paused = monitor.Observe(Main, 500, 500, 400, Start.AddMinutes(11), options, false, out bool pauseWarn);
        Assert.False(pauseWarn);
        Assert.Null(paused.Stalled);
        Assert.Null(paused.NoProgressSeconds);
        Assert.Equal(100L, paused.PendingTotal);
    }
}
