using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace IoTSharp.Data.SonnetDB;

/// <summary>将同值属性的上报时间按设备合并到一条有界 UPDATE，不改动字段值及类型。</summary>
internal sealed class SonnetDbAttributeWatermarkWriter : IQueuedAttributeWatermarkWriter
{
    /// <summary>只在已执行预读的可串行化事务上运行。设备和键分别配对，未上报的键不推进。</summary>
    public Task<int> UpdateAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeWatermark> rows,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (context.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("属性时间更新要求与预读共用可串行化事务。");
        if (rows.Count is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(rows));

        // 所有值均通过关系提供程序绑定，SQL 只拼接固定列名和参数序号。
        var parameters = new List<object> { (int)DataCatalog.AttributeLatest };
        string Parameter(object value)
        {
            var index = parameters.Count;
            parameters.Add(value);
            return "{" + index.ToString(CultureInfo.InvariantCulture) + "}";
        }

        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        var devices = new List<string>();
        var cases = new List<string>();
        var predicates = new List<string>();
        foreach (var group in rows.GroupBy(row => row.DeviceId))
        {
            token.ThrowIfCancellationRequested();
            var timestamp = group.First().ReportedUtc;
            if (devices.Count >= 16 || group.Count() > 64 || group.Any(row => row.ReportedUtc != timestamp))
                throw new InvalidOperationException("属性时间批次超过上限或同设备出现多个时间戳。");
            var device = Parameter(group.Key);
            var time = Parameter(timestamp);
            devices.Add(device);
            var names = new List<string>();
            foreach (var row in group)
            {
                if (!keys.TryGetValue(row.KeyName, out var key))
                    keys.Add(row.KeyName, key = Parameter(row.KeyName));
                names.Add(key);
            }
            cases.Add($"WHEN \"DeviceId\" = {device} THEN {time}");
            predicates.Add($"(\"DeviceId\" = {device} AND \"DateTime\" < {time} AND \"KeyName\" IN ({string.Join(",", names)}))");
        }

        // 单设备以 Catalog、DeviceId 等值与 KeyName IN 定位复合键，多设备按设备索引缩小候选。
        var deviceFilter = devices.Count == 1 ? string.Empty : "\"DeviceId\" IN (" + string.Join(",", devices) + ") AND ";
        var sql = "UPDATE \"DataStorage\" SET \"DateTime\" = CASE " + string.Join(" ", cases)
            + " ELSE \"DateTime\" END WHERE \"Catalog\" = {0} AND " + deviceFilter
            + "(" + string.Join(" OR ", predicates) + ")";
        return context.Database.ExecuteSqlRawAsync(sql, parameters, token);
    }
}
