#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.EventBus;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.Test.Devices;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Data.Mq;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证设备活动发布确认与合并窗口之间的边界。</summary>
public sealed class SonnetMqActiveEventCoalescerTests
{
    /// <summary>同设备并发上报等待首发结果，失败后由下一次观测立即补发，成功后才合并。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentSameStatus_OnlyCoalescesAfterSuccess(bool failFirst)
    {
        using var services = CreateServices();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var id = Guid.NewGuid();
        var coalescer = services.GetRequiredService<SonnetMqActiveEventCoalescer>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        async Task Publish(DeviceActivityStatus status)
        {
            Assert.Equal(id, status.DeviceId);
            if (Interlocked.Increment(ref attempts) != 1)
                return;
            entered.SetResult();
            await release.Task.WaitAsync(token);
            if (failFirst)
                throw new TimeoutException();
        }

        var first = coalescer.PublishAsync(id, ActivityStatus.Activity, Publish, token).AsTask();
        await entered.Task.WaitAsync(token);
        var concurrent = coalescer.PublishAsync(id, ActivityStatus.Activity, Publish, token).AsTask();
        Assert.False(concurrent.IsCompleted);
        release.SetResult();
        if (failFirst)
            await Assert.ThrowsAsync<TimeoutException>(() => first);
        else
            Assert.NotNull(await first);
        var retry = await concurrent;
        Assert.Equal(failFirst, retry != null);
        Assert.Null(await coalescer.PublishAsync(id, ActivityStatus.Activity, Publish, token));
        Assert.Equal(failFirst ? 2 : 1, attempts);
    }

    /// <summary>同设备状态反转保持观察顺序，其他设备不受阻，取消等待者不会释放正在使用的锁。</summary>
    [Fact]
    public async Task StateChanges_AreOrderedAndDoNotBlockAnotherDevice()
    {
        using var services = CreateServices();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = new CancellationTokenSource();
        var token = timeout.Token;
        var coalescer = services.GetRequiredService<SonnetMqActiveEventCoalescer>();
        var id = Guid.NewGuid();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new List<ActivityStatus>();
        async Task Publish(DeviceActivityStatus status)
        {
            observed.Add(status.Activity);
            if (observed.Count == 1)
            {
                firstEntered.SetResult();
                await firstAck.Task.WaitAsync(token);
            }
        }

        var first = coalescer.PublishAsync(id, ActivityStatus.Activity, Publish, token).AsTask();
        await firstEntered.Task.WaitAsync(token);
        var pending = coalescer.PublishAsync(id, ActivityStatus.Inactivity, Publish, cancelled.Token).AsTask();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(token));
        var inactive = coalescer.PublishAsync(id, ActivityStatus.Inactivity, Publish, token).AsTask();
        var active = coalescer.PublishAsync(id, ActivityStatus.Activity, Publish, token).AsTask();
        var other = await coalescer.PublishAsync(Guid.NewGuid(), ActivityStatus.Activity, _ => Task.CompletedTask, token);
        Assert.NotNull(other);
        Assert.Single(observed);
        firstAck.SetResult();
        await Task.WhenAll(first, inactive, active).WaitAsync(token);
        Assert.Equal(new[] { ActivityStatus.Activity, ActivityStatus.Inactivity, ActivityStatus.Activity }, observed);
    }

    /// <summary>反转通知结果未知时，不允许原有确认状态阻拦下一个真实观测。</summary>
    [Fact]
    public async Task FailedReversal_ReassertsLastActivityImmediately()
    {
        using var services = CreateServices();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var coalescer = services.GetRequiredService<SonnetMqActiveEventCoalescer>();
        var id = Guid.NewGuid();
        Assert.NotNull(await coalescer.PublishAsync(id, ActivityStatus.Activity, _ => Task.CompletedTask, token));
        await Assert.ThrowsAsync<TimeoutException>(() => coalescer.PublishAsync(id, ActivityStatus.Inactivity,
            _ => Task.FromException(new TimeoutException()), token).AsTask());
        Assert.NotNull(await coalescer.PublishAsync(id, ActivityStatus.Activity, _ => Task.CompletedTask, token));
    }

    /// <summary>真实发布入口遇到已关闭的客户端后，更换客户端重试只入队一次。</summary>
    [Fact]
    public async Task Publisher_ClosedClientDoesNotSuppressRetryThroughHealthyClient()
    {
        using var services = CreateServices();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var coalescer = services.GetRequiredService<SonnetMqActiveEventCoalescer>();
        var id = Guid.NewGuid();
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var directory = Directory.CreateTempSubdirectory("iotsharp-active-confirm-");
        try
        {
            var connection = $"Data Source={directory.FullName};Mode=Embedded";
            var unavailable = new SndbMqClient(connection);
            unavailable.Dispose();
            var failed = new SonnetMqPublisher(unavailable, coalescer);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => failed.PublishActive(id, ActivityStatus.Activity).WaitAsync(token));

            using var client = new SndbMqClient(connection);
            var publisher = new SonnetMqPublisher(client, coalescer);
            await publisher.PublishActive(id, ActivityStatus.Activity).WaitAsync(token);
            await publisher.PublishActive(id, ActivityStatus.Activity).WaitAsync(token);
            var stats = await client.GetStatsAsync("iotsharp.services.platform.active", token);
            Assert.Equal(1, stats.NextOffset);
        }
        finally
        {
            if (directory.Parent?.FullName == parent && Directory.Exists(directory.FullName))
                directory.Delete(recursive: true);
        }
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        ControlledPublisher.AddDeviceDatabase(services);
        services.AddSingleton<SonnetMqActiveEventCoalescer>();
        return services.BuildServiceProvider();
    }
}
