#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp.EdgeSdk.MQTT;

/// <summary>仅描述本次 MQTT 发布的结果，不表示平台已持久化属性或执行规则。</summary>
public enum AttributeReportKind
{
    /// <summary>相对上次确认的完整快照无变化，本次没有发包。</summary>
    Unchanged,
    /// <summary>已按原属性消息格式上报全部字段。</summary>
    Full,
    /// <summary>已按原属性消息格式上报新增或变化的字段。</summary>
    Delta
}

/// <summary>
/// 单个设备的可选差量上报器。调用者每次提供完整属性快照并等待上次调用结束。
/// 只适合可合并状态，需逐次触发规则、心跳或刷新上报时间的消息继续使用原上传方法。
/// </summary>
public sealed class AttributeDeltaReporter
{
    private readonly Func<object?> _connectedSession;
    private readonly Func<object, byte[], CancellationToken, Task<bool>> _publish;
    private readonly TimeSpan _fullInterval;
    private readonly TimeProvider _clock;
    private Dictionary<string, string>? _confirmed;
    private object? _session;
    private long _lastFull;
    private int _active;

    /// <summary>以连接对象标识会话，调用方负责每次连接分配新会话。</summary>
    internal AttributeDeltaReporter(Func<object?> connectedSession,
        Func<object, byte[], CancellationToken, Task<bool>> publish, TimeSpan fullInterval, TimeProvider clock)
    {
        if (fullInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(fullInterval));
        _connectedSession = connectedSession;
        _publish = publish;
        _fullInterval = fullInterval;
        _clock = clock;
    }

    /// <summary>
    /// 首次、换连接、发布未确认或到达校准周期时发送完整快照，其他调用只发送有变化的顶层属性。
    /// 字段名区分大小写，嵌套值整体比较。缺省键和 null 都不代表删除远端属性。
    /// 不启动后台任务，校准在下次调用执行。并发调用会被拒绝，发送最多等待 30 秒。
    /// </summary>
    /// <param name="snapshot">完整 JSON 对象，最多 1,024 个顶层键和 1 MiB 序列化数据。</param>
    /// <param name="cancellationToken">取消本次发布，已发出但未确认时下次强制全量。</param>
    /// <param name="forceFull">设备重置或外部配置改变时主动校准全部属性。</param>
    /// <returns>本次全量、增量或无变化的发送结果。</returns>
    public async Task<AttributeReportKind> ReportAsync(object snapshot,
        CancellationToken cancellationToken = default, bool forceFull = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("同一设备的属性上报必须按顺序等待完成。");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var token = deadline.Token;
            token.ThrowIfCancellationRequested();
            var session = _connectedSession() ?? throw new InvalidOperationException("MQTT 尚未连接。");
            var full = forceFull || _confirmed == null || !ReferenceEquals(_session, session)
                || _clock.GetElapsedTime(_lastFull) >= _fullInterval;
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            if (payload.Length > 1024 * 1024)
                throw new ArgumentException("属性快照超过 1 MiB。", nameof(snapshot));

            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("属性快照必须是 JSON 对象。", nameof(snapshot));
            var next = new Dictionary<string, string>(StringComparer.Ordinal);
            var changes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                var key = property.Name;
                var raw = property.Value.GetRawText();
                if (next.Count >= 1024 || !next.TryAdd(key, raw))
                    throw new ArgumentException("属性快照键重复或数量超过 1,024。", nameof(snapshot));
                if (!full && (!_confirmed!.TryGetValue(key, out var previous) || raw != previous))
                    changes.Add(key, property.Value);
            }
            if (next.Count == 0)
                throw new ArgumentException("不能上报空属性快照。", nameof(snapshot));
            if (!full && changes.Count == 0)
            {
                // 本地遗忘本次未采集的键。该键恢复时即使值未变化，也会再次上报。
                _confirmed = next;
                return AttributeReportKind.Unchanged;
            }
            if (!full)
                payload = JsonSerializer.SerializeToUtf8Bytes(changes);
            // 发送状态未知时清空比较基线，防止下一次恰好回到旧值而被误判为无需发送。
            _confirmed = null;
            _session = null;
            var acknowledged = await _publish(session, payload, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!acknowledged || !ReferenceEquals(session, _connectedSession()))
                throw new InvalidOperationException("MQTT 属性发布未确认或连接已切换。");
            _confirmed = next;
            _session = session;
            if (full)
                _lastFull = _clock.GetTimestamp();
            return full ? AttributeReportKind.Full : AttributeReportKind.Delta;
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }
}
