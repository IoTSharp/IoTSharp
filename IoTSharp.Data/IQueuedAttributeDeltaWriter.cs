#nullable enable
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp.Data;

/// <summary>已核验的候选属性与原始持久化快照。新增键的原始快照为空，更新键保留原始时间和来源。</summary>
public sealed record QueuedAttributeDelta(AttributeLatest Value, AttributeLatest? Existing);

/// <summary>无规则属性批次的差量保存入口。上游负责设备、租户、来源权限、键顺序和本机缓存。</summary>
public interface IQueuedAttributeDeltaWriter
{
    /// <summary>
    /// 一次原子提交本批变化，返回实际写入的属性行数。同值和旧数据不刷新持久化时间。
    /// 调用方必须在提交确认后才发布缓存变更，返回行数不符时应丢弃本批缓存候选。
    /// </summary>
    /// <param name="context">已核实目标的专用上下文，调用前不得开启事务。</param>
    /// <param name="rows">同一批中每个设备和键最多一个候选，最多 1,024 项。</param>
    /// <param name="token">原派发的取消令牌。</param>
    Task<int> UpsertAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeDelta> rows, CancellationToken token);
}
