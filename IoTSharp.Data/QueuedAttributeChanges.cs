#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;

namespace IoTSharp.Data;

/// <summary>仅推进指定设备属性的上报时间，值、类型、来源保持不变。</summary>
public readonly record struct QueuedAttributeWatermark(Guid DeviceId, string KeyName, DateTime ReportedUtc);

/// <summary>支持集合更新的提供程序可在独占队列事务内推进已核验的逐键时间。</summary>
public interface IQueuedAttributeWatermarkWriter
{
    /// <summary>复用属性预读所在的事务，返回实际更新行数。提交或回滚由调用方负责。</summary>
    Task<int> UpdateAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeWatermark> rows, CancellationToken token);
}

/// <summary>
/// 仅为启用水位更新的 SonnetDB 依赖容器记录冲突。连续两批明确回滚后，后续批次在 30 秒内使用原保存路径。
/// 不持有消息、设备、事务或数据库上下文。
/// </summary>
public sealed class QueuedAttributeWatermarkBackoff(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private int _conflicts;
    private long _pausedAt;

    /// <summary>只在请求到达时判断是否恢复，不创建等待任务。</summary>
    internal bool ShouldBypass()
    {
        lock (_gate)
        {
            if (_conflicts < 2)
                return false;
            if (_clock.GetElapsedTime(_pausedAt) < TimeSpan.FromSeconds(30))
                return true;
            _conflicts = 0;
            return false;
        }
    }

    /// <summary>只统计提交成功和确定性冲突。其他分区已在途的结果不能提前结束或延长现有退避。</summary>
    internal void RecordCommit(bool conflict)
    {
        lock (_gate)
        {
            if (_conflicts >= 2)
                return;
            _conflicts = conflict ? _conflicts + 1 : 0;
            if (_conflicts == 2)
                _pausedAt = _clock.GetTimestamp();
        }
    }
}

/// <summary>汇总单次属性保存的实际决定，失败或回退时随独占上下文一起丢弃。</summary>
internal sealed class QueuedAttributeChanges(bool collectWatermarks = false)
{
    private int _changed;
    private int _unchanged;
    internal int Inserted;
    internal int Older;
    internal List<QueuedAttributeWatermark>? Watermarks { get; } = collectWatermarks ? [] : null;

    /// <summary>沿用原字段转换和同时间戳排序，严格按类型比较。仅同来源的同值字段允许合并推进时间。</summary>
    internal void Apply(AttributeLatest row, KeyValuePair<string, object> item, DataSide source, DateTime reportedUtc)
    {
        var oldType = row.Type;
        // ToObject 对 DateTime 返回的是上报时间，比较时必须读取属性值本身。
        var before = oldType == DataType.DateTime ? row.Value_DateTime : row.ToObject();
        row.FillKVToMe(item);
        var equal = oldType == row.Type && (row.Type switch
        {
            DataType.DateTime => Equals(before, row.Value_DateTime),
            DataType.Binary => before is byte[] bytes && row.Value_Binary != null && bytes.AsSpan().SequenceEqual(row.Value_Binary),
            _ => Equals(before, row.ToObject())
        });
        if (!equal)
        {
            _changed++;
            row.DateTime = reportedUtc;
            return;
        }

        _unchanged++;
        if (before is byte[] original)
            row.Value_Binary = original;
        if (row.DateTime == reportedUtc)
            return;
        if (Watermarks != null && row.DataSide == source && row.DateTime < reportedUtc)
            Watermarks.Add(new(row.DeviceId, row.KeyName, reportedUtc));
        else
            row.DateTime = reportedUtc;
    }

    /// <summary>只在数据库保存成功后统计，避免把回退重试计成多次写入。</summary>
    internal void RecordSaved()
    {
        SonnetMqProcessingMetrics.RecordAttributeFields("inserted", Inserted);
        SonnetMqProcessingMetrics.RecordAttributeFields("changed", _changed);
        SonnetMqProcessingMetrics.RecordAttributeFields("unchanged", _unchanged);
        SonnetMqProcessingMetrics.RecordAttributeFields("older", Older);
        if (Watermarks is { Count: > 0 })
            SonnetMqProcessingMetrics.RecordAttributeWatermarks(Watermarks.Count);
    }
}

internal static partial class SonnetMqProcessingMetrics
{
    // 分部类字段初始化没有跨文件顺序保证，首次使用时再基于共享 Meter 建立计数器。
    private static class AttributeInstruments
    {
        internal static readonly Counter<long> Fields = Meter.CreateCounter<long>("attribute.fields", "{field}");
        internal static readonly Counter<long> Watermarks = Meter.CreateCounter<long>("attribute.watermark.fields", "{field}");
        internal static readonly Counter<long> Batches = Meter.CreateCounter<long>("attribute.watermark.batches", "{batch}");
    }

    /// <summary>仅使用固定结果标签，避免记录设备、属性名和原始数据。</summary>
    internal static void RecordAttributeFields(string outcome, int count)
    {
        if (count > 0 && AttributeInstruments.Fields.Enabled)
            AttributeInstruments.Fields.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
    }

    /// <summary>成功合并推进的水位行数，属于未变化字段的子集。</summary>
    internal static void RecordAttributeWatermarks(int count) => AttributeInstruments.Watermarks.Add(count);

    /// <summary>冲突是一次明确回滚，后续返回的批次结果单独记录，不作为消费确认数量。</summary>
    internal static void RecordWatermarkBatch(string outcome)
        => AttributeInstruments.Batches.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
