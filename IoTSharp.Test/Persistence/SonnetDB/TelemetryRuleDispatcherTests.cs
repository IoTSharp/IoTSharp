#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.EventBus;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证单个遥测批次内的设备顺序、并发上限及失败后的收尾行为。</summary>
public sealed class TelemetryRuleDispatcherTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Serial_PreservesOriginalBatchOrder(int concurrency)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var a = Guid.NewGuid();
        PlayloadData[] batch = [new() { DeviceId = a }, new() { DeviceId = Guid.NewGuid() }, new() { DeviceId = a }];
        var seen = new List<PlayloadData>();
        await TelemetryRuleDispatcher.RunAsync(batch, concurrency, message =>
        {
            seen.Add(message);
            return Task.CompletedTask;
        }, deadline.Token);
        Assert.Equal(batch, seen);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(128, 16)]
    public async Task Parallel_OverlapsDevicesAndSerializesEachDevice(int concurrency, int limit)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var devices = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
        var batch = devices.Concat(devices).Select(id => new PlayloadData { DeviceId = id }).ToArray();
        var seen = new ConcurrentQueue<PlayloadData>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = new ConcurrentDictionary<Guid, bool>();
        async Task Run(PlayloadData message)
        {
            Assert.True(running.TryAdd(message.DeviceId, true));
            Assert.InRange(running.Count, 1, limit);
            seen.Enqueue(message);
            if (seen.Count == limit)
                started.TrySetResult();
            await release.Task.WaitAsync(deadline.Token);
            Assert.True(running.TryRemove(message.DeviceId, out _));
        }

        var dispatch = TelemetryRuleDispatcher.RunAsync(batch, concurrency, Run, deadline.Token);
        try
        {
            await started.Task.WaitAsync(deadline.Token);
            Assert.Equal(limit, seen.Count);
            Assert.False(dispatch.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        await dispatch.WaitAsync(deadline.Token);
        Assert.Empty(running);
        Assert.Equal(batch.Length, seen.Count);
        foreach (var id in devices)
            Assert.Equal(batch.Where(m => m.DeviceId == id), seen.Where(m => m.DeviceId == id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureOrCancellation_DrainsStartedRulesWithoutDispatchingMore(bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        var a = Guid.NewGuid();
        PlayloadData[] batch = [new() { DeviceId = a }, new() { DeviceId = Guid.NewGuid() },
            new() { DeviceId = a }, new() { DeviceId = Guid.NewGuid() }];
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<PlayloadData>();
        var error = new InvalidOperationException("rule failed");
        Task Run(PlayloadData message)
        {
            seen.Enqueue(message);
            if (message == batch[0])
                return release.Task.WaitAsync(deadline.Token);
            if (!cancel)
                throw error;
            stop.Cancel();
            return Task.CompletedTask;
        }

        var dispatch = TelemetryRuleDispatcher.RunAsync(batch, 2, Run, stop.Token);
        try
        {
            Assert.Equal(batch.Take(2), seen);
            Assert.False(dispatch.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch.WaitAsync(deadline.Token));
        else
            Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.WaitAsync(deadline.Token)));
        Assert.Equal(batch.Take(2), seen);
    }
}
