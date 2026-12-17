using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>记录当前消费者进程内异常退出的订阅。只暴露固定事件类型，不读取队列或输出业务载荷。</summary>
internal sealed class SonnetMqSubscriptionHealth : IHealthCheck
{
    private readonly HashSet<string> _halted = new(StringComparer.Ordinal);

    /// <summary>订阅退出后保持告警，原始位点和副作用需要独立核对。</summary>
    internal void Halt(string kind)
    {
        lock (_halted)
            _halted.Add(kind);
    }

    /// <summary>报告订阅是否异常退出。存活状态无法证明队列已追平。</summary>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_halted)
            return Task.FromResult(_halted.Count == 0
                ? HealthCheckResult.Healthy("未检测到 SonnetMQ 订阅异常退出。")
                : HealthCheckResult.Unhealthy($"SonnetMQ 订阅已停止，请先核对未确认批次。{string.Join(", ", _halted)}"));
    }
}
