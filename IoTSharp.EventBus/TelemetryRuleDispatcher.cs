using IoTSharp.Data;

namespace IoTSharp.EventBus;

/// <summary>在单个已完成存储的批次内调度规则。每台设备仅由一个执行槽按原顺序处理。</summary>
internal static class TelemetryRuleDispatcher
{
    private const int MaxConcurrency = 16;

    /// <summary>最多同时执行 16 台设备的规则。失败或取消后等待已启动的调用结束，向上层传播原异常。</summary>
    /// <param name="messages">已经完成存储的有序消息或连续前缀。</param>
    /// <param name="concurrency">并发设备数。小于等于 1 时保持原始跨设备顺序。</param>
    /// <param name="run">单条消息的完整规则调用，允许不同设备并发调用。</param>
    /// <param name="cancellationToken">停止派发后续消息，不中断已启动的规则。</param>
    internal static async Task RunAsync(IReadOnlyCollection<PlayloadData> messages, int concurrency,
        Func<PlayloadData, Task> run, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (concurrency <= 1 || messages.Count <= 1)
        {
            foreach (var message in messages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await run(message).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        var devices = messages.GroupBy(static message => message.DeviceId).ToArray();
        var workers = new Task[Math.Min(devices.Length, Math.Min(concurrency, MaxConcurrency))];
        int nextDevice = -1;
        int stopped = 0;
        for (int slot = 0; slot < workers.Length; slot++)
            workers[slot] = RunSlotAsync();

        await Task.WhenAll(workers).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        async Task RunSlotAsync()
        {
            try
            {
                // 每组只领取一次。空闲槽可以接手下一台设备，无需为每条消息创建任务。
                for (int index = Interlocked.Increment(ref nextDevice); index < devices.Length;
                     index = Interlocked.Increment(ref nextDevice))
                {
                    foreach (var message in devices[index])
                    {
                        if (Volatile.Read(ref stopped) != 0)
                            return;
                        cancellationToken.ThrowIfCancellationRequested();
                        await run(message).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                Interlocked.Exchange(ref stopped, 1);
                throw;
            }
        }
    }
}
