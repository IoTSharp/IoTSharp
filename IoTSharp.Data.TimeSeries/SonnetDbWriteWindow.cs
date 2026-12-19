using Microsoft.Extensions.Logging;

namespace IoTSharp.Storage;

/// <summary>只在当前工作器的诊断期限内汇总写入。每批结束时一次记账，避免同批的组数和请求数跨窗口。</summary>
internal sealed class SonnetDbWriteWindow : IDisposable
{
    private static readonly AsyncLocal<SonnetDbWriteWindow?> Current = new();
    private readonly SonnetDbWriteWindow? _previous = Current.Value;
    private readonly Lock _gate = new();
    private volatile Dictionary<(bool Configured, bool AutoCreate, int Limit, string Reason), Totals>? _totals = new();

    internal SonnetDbWriteWindow() => Current.Value = this;

    /// <summary>启动诊断结束后不再分配设备集合。已开始但未在期限内完成的批次不计入窗口。</summary>
    internal static Batch? BeginBatch(bool configured, bool autoCreate, int limit, string reason)
        => Current.Value is { _totals: not null } window ? new Batch(window, configured, autoCreate, limit, reason) : null;

    /// <summary>设备标识只在本批去重，汇总仅保留设备数。每批设备去重上限与主遥测拉取上限相同。</summary>
    internal sealed class Batch(SonnetDbWriteWindow owner, bool configured, bool autoCreate, int limit, string reason)
    {
        private readonly HashSet<Guid> _devices = new();
        internal int Requests, Appends, ColumnChanges, RowSplits, ByteSplits, SchemaChanges;

        internal void Observe(Guid device)
        {
            if (_devices.Count < 1000)
                _devices.Add(device);
        }

        /// <summary>失败批次仍统计实际尝试的请求和取得行数回执的部分，不把它们当作队列确认。</summary>
        internal void Complete(int messages, int groups, int written, bool success)
        {
            lock (owner._gate)
            {
                if (owner._totals is not { } totals)
                    return;
                var key = (configured, autoCreate, limit, reason);
                if (!totals.TryGetValue(key, out var value))
                    totals.Add(key, value = new Totals());
                value.Batches++;
                value.Failed += success ? 0 : 1;
                value.Messages += messages;
                value.Devices += _devices.Count;
                value.Written += written;
                value.Groups += groups;
                value.Requests += Requests;
                value.Appends += Appends;
                value.ColumnChanges += ColumnChanges;
                value.RowSplits += RowSplits;
                value.ByteSplits += ByteSplits;
                value.SchemaChanges += SchemaChanges;
            }
        }
    }

    /// <summary>按固定的配置和分组判定汇总，日志不含连接串、列名、设备或测量值。</summary>
    internal void Flush(ILogger logger, int seconds)
    {
        Dictionary<(bool Configured, bool AutoCreate, int Limit, string Reason), Totals> completed;
        lock (_gate)
        {
            if (_totals is not { Count: > 0 })
                return;
            completed = _totals;
            _totals = new();
        }
        foreach (var (key, t) in completed)
            logger.LogInformation(
                "SonnetMQ telemetry writes over {Seconds}s. Configured={Configured} AutoCreate={AutoCreate} Limit={Limit} Reason={Reason} Batches={Batches} Failed={Failed} Messages={Messages} Devices={Devices} Written={Written} Groups={Groups} Requests={Requests} Appends={Appends} ColumnChanges={ColumnChanges} RowSplits={RowSplits} ByteSplits={ByteSplits} SchemaChanges={SchemaChanges}",
                seconds, key.Configured, key.AutoCreate, key.Limit, key.Reason, t.Batches, t.Failed, t.Messages,
                t.Devices, t.Written, t.Groups, t.Requests, t.Appends, t.ColumnChanges, t.RowSplits, t.ByteSplits, t.SchemaChanges);
    }

    /// <summary>禁用所有继承此窗口的异步调用，并恢复当前上下文。</summary>
    public void Dispose()
    {
        lock (_gate)
            _totals = null;
        if (Current.Value == this)
            Current.Value = _previous;
    }

    private sealed class Totals
    {
        internal long Batches, Failed, Messages, Devices, Written, Groups, Requests, Appends,
            ColumnChanges, RowSplits, ByteSplits, SchemaChanges;
    }
}
