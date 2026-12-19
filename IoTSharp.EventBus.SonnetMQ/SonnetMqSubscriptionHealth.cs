using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace IoTSharp.EventBus.SonnetMQ;

/// <summary>记录主动暂停和异常退出的订阅。只暴露固定事件类型，不读取队列或输出业务载荷。</summary>
internal sealed class SonnetMqSubscriptionHealth : IHealthCheck
{
    private readonly HashSet<string> _halted = new(StringComparer.Ordinal);
    private bool _telemetryPaused;
    private string _preview = string.Empty;

    /// <summary>预览结果仅说明当前快照的检查状态，不能使暂停的订阅转为就绪。</summary>
    internal void ReportPreview(bool verified)
    {
        lock (_halted)
            _preview = verified ? "核验预览通过，尚未确认。" : "核验预览未通过，保留原位点。";
    }

    /// <summary>启动时即标记维护暂停，避免首次就绪探测误报可消费。</summary>
    internal void PauseTelemetry()
    {
        lock (_halted)
            _telemetryPaused = true;
    }

    /// <summary>订阅退出后保持告警，原始位点和副作用需要独立核对。</summary>
    internal void Halt(string kind)
    {
        lock (_halted)
            _halted.Add(kind);
    }

    /// <summary>同时报告主动暂停和异常退出，维护期间仍保留其他订阅的故障信息。</summary>
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_halted)
        {
            if (!_telemetryPaused && _halted.Count == 0)
                return Task.FromResult(HealthCheckResult.Healthy("未检测到 SonnetMQ 订阅异常退出。"));
            var paused = _telemetryPaused
                ? $"SonnetMQ 已按配置主动暂停 {SonnetMqEventKinds.TelemetryData}, {SonnetMqEventKinds.TelemetryRecovery}。"
                : string.Empty;
            var halted = _halted.Count == 0
                ? string.Empty
                : $"SonnetMQ 订阅异常停止，请先核对未确认批次。{string.Join(", ", _halted)}";
            return Task.FromResult(HealthCheckResult.Unhealthy(paused + _preview + halted));
        }
    }
}
