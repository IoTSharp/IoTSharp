#nullable enable

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.EdgeSdk.MQTT;
using Xunit;

namespace IoTSharp.Test.Transport.Mqtt;

/// <summary>按实际 SDK 状态机验证发送内容、连接切换和未确认发布的边界。</summary>
public sealed class AttributeDeltaReporterTests
{
    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public long Ticks { get; set; }
        public override long GetTimestamp() => Ticks;
    }

    /// <summary>上报完整对象，只有变化的键进入增量，差量不延后完整校准周期。</summary>
    [Fact]
    public async Task ReportAsync_PreservesNamesTypesAndPeriodicFullReports()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var clock = new Clock();
        var session = new object();
        var packets = new List<string>();
        var period = TimeSpan.FromMinutes(5);
        var reporter = new AttributeDeltaReporter(() => session, (_, bytes, _) =>
        {
            packets.Add(Encoding.UTF8.GetString(bytes));
            return Task.FromResult(true);
        }, period, clock);
        var first = new { Key = 1, key = false, Nested = new[] { 1, 2 } };
        var second = new { Key = "1", key = false, Nested = new[] { 1, 3 } };
        Assert.Equal(AttributeReportKind.Full, await reporter.ReportAsync(first, token));
        Assert.Equal(AttributeReportKind.Unchanged, await reporter.ReportAsync(first, token));
        clock.Ticks = period.Ticks - 1;
        Assert.Equal(AttributeReportKind.Delta, await reporter.ReportAsync(second, token));
        Assert.Equal(JsonSerializer.Serialize(first), packets[0]);
        Assert.Equal("""{"Key":"1","Nested":[1,3]}""", packets[1]);
        clock.Ticks++;
        Assert.Equal(AttributeReportKind.Full, await reporter.ReportAsync(second, token));
        Assert.Equal(JsonSerializer.Serialize(second), packets[2]);
        session = new object();
        Assert.Equal(AttributeReportKind.Full, await reporter.ReportAsync(second, token));
        Assert.Equal(AttributeReportKind.Full, await reporter.ReportAsync(second, token, forceFull: true));
        Assert.Equal(5, packets.Count);
    }

    /// <summary>网络失败后即使恢复原值也要重新发全量，不将原基线错误地视为最新状态。</summary>
    [Theory]
    [InlineData("reject")]
    [InlineData("lost")]
    [InlineData("reconnect")]
    [InlineData("cancel")]
    public async Task ReportAsync_UnconfirmedPublishInvalidatesBaseline(string failure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var session = new object();
        var packets = new List<string>();
        var reporter = new AttributeDeltaReporter(() => session, (_, bytes, _) =>
        {
            packets.Add(Encoding.UTF8.GetString(bytes));
            if (packets.Count == 2)
            {
                if (failure == "lost")
                    throw new TimeoutException();
                if (failure == "reconnect")
                    session = new object();
                if (failure == "cancel")
                    cancellation.Cancel();
                return Task.FromResult(failure != "reject");
            }
            return Task.FromResult(true);
        }, TimeSpan.FromMinutes(5), new Clock());
        var original = new { Model = "A", State = 1 };
        await reporter.ReportAsync(original, timeout.Token);
        var attempt = reporter.ReportAsync(new { Model = "A", State = 2 }, cancellation.Token);
        if (failure == "lost")
            await Assert.ThrowsAsync<TimeoutException>(() => attempt);
        else if (failure == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);
        Assert.Equal(AttributeReportKind.Full, await reporter.ReportAsync(original, timeout.Token));
        Assert.Equal(packets[0], packets[2]);
        Assert.Equal("""{"State":2}""", packets[1]);
    }

    /// <summary>在途发送未结束时拒绝并发调用，不排队、不改变比较基线。</summary>
    [Fact]
    public async Task ReportAsync_RejectsOverlapAndInvalidSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var session = new object();
        var sent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reporter = new AttributeDeltaReporter(() => session, (_, _, stop) => sent.Task.WaitAsync(stop),
            TimeSpan.FromMinutes(5), new Clock());
        var first = reporter.ReportAsync(new { State = true }, token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reporter.ReportAsync(new { State = false }, token));
        sent.SetResult(true);
        Assert.Equal(AttributeReportKind.Full, await first);
        await Assert.ThrowsAsync<ArgumentException>(() => reporter.ReportAsync(new int[] { 1 }, token));
        await Assert.ThrowsAsync<ArgumentException>(() => reporter.ReportAsync(new { }, token));
        using var duplicate = JsonDocument.Parse("""{"x":1,"x":2}""");
        await Assert.ThrowsAsync<ArgumentException>(() => reporter.ReportAsync(duplicate.RootElement, token));
        Assert.Equal(AttributeReportKind.Unchanged, await reporter.ReportAsync(new { State = true }, token));
    }
}
