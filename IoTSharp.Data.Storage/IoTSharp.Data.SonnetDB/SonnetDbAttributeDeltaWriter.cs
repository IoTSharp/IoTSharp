#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace IoTSharp.Data.SonnetDB;

/// <summary>按已核验的设备、键和原始快照保存变化项，不进行第二轮属性预读。</summary>
internal sealed class SonnetDbAttributeDeltaWriter(bool nativeUpsert) : IQueuedAttributeDeltaWriter
{
    /// <inheritdoc />
    public async Task<int> UpsertAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeDelta> rows,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(rows);
        token.ThrowIfCancellationRequested();
        if (rows.Count > 1024)
            throw new ArgumentOutOfRangeException(nameof(rows));
        if (rows.Count == 0)
            return 0;

        // 先完整校验和复制快照，避免后续分块发送期间外部更改原始对象。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        var changes = new List<QueuedAttributeDelta>(rows.Count);
        var seen = new HashSet<(Guid, string)>();
        foreach (var delta in rows)
        {
            deadline.Token.ThrowIfCancellationRequested();
            var row = delta.Value;
            var original = delta.Existing;
            if (row.Catalog != DataCatalog.AttributeLatest || row.DeviceId == Guid.Empty
                || string.IsNullOrEmpty(row.KeyName) || row.DateTime == default || !Enum.IsDefined(row.DataSide)
                || !seen.Add((row.DeviceId, row.KeyName))
                || string.Equals(row.KeyName, Constants._EdgeCollectionConfig, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.KeyName, Constants._EdgeCollectionConfigVersion, StringComparison.OrdinalIgnoreCase)
                || string.Equals(row.KeyName, Constants._EdgeCollectionConfigUpdatedAt, StringComparison.OrdinalIgnoreCase)
                || original != null && (original.Catalog != DataCatalog.AttributeLatest || original.DeviceId != row.DeviceId
                    || original.KeyName != row.KeyName))
                throw new InvalidOperationException("属性差量包含无效或重复的设备键、受保护配置键或错误来源。");

            var value = Copy(row);
            if (Field(value) == null || value.Type == DataType.Double && !double.IsFinite(value.Value_Double!.Value))
                throw new InvalidOperationException("属性差量缺少有效的类型值。");
            var before = original == null ? null : Copy(original);
            if (before != null)
            {
                if (value.DateTime < before.DateTime || Same(before, value))
                    continue;
                value.DataSide = before.DataSide;
            }
            changes.Add(new(value, before));
        }
        if (changes.Count == 0)
            return 0;
        if (context.Database.ProviderName != "SonnetDB.EntityFrameworkCore" || context.Database.CurrentTransaction != null)
            throw new InvalidOperationException("属性差量写入要求独立的 SonnetDB 事务。");
        return nativeUpsert
            ? await SaveNativeAsync(context, changes, deadline.Token)
            : await SaveTrackedAsync(context, changes, deadline.Token);
    }

    /// <summary>只对差量模型增加行条件，保留原始表、复合主键和其他业务上下文的并发语义。</summary>
    private sealed class DeltaContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        // 差量保存完成后由调用方统一发布缓存，不能在 SaveChanges 中再次触发外部失效。
        protected override bool PublishesAttributeInvalidations => false;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            var rows = modelBuilder.Entity<DataStorage>();
            rows.Property(r => r.DateTime).IsConcurrencyToken();
            rows.Property(r => r.Type).IsConcurrencyToken();
            rows.Property(r => r.DataSide).IsConcurrencyToken();
        }
    }

    /// <summary>使用现有提供程序的事务批量 DML，旧快照时间或来源冲突时由实际影响行数阻止提交。</summary>
    private static async Task<int> SaveTrackedAsync(ApplicationDbContext context, List<QueuedAttributeDelta> changes,
        CancellationToken token)
    {
        var options = (DbContextOptions<ApplicationDbContext>)context.GetService<IDbContextOptions>();
        await using var writes = new DeltaContext(options);
        if (!writes.Model.FindEntityType(typeof(DataStorage))!.FindProperty(nameof(DataStorage.DateTime))!.IsConcurrencyToken)
            throw new InvalidOperationException("差量写入缺少时间并发保护。");
        writes.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            if (change.Existing is not { } original)
                writes.AttributeLatest.Add(change.Value);
            else
            {
                writes.AttributeLatest.Attach(original);
                original.DateTime = change.Value.DateTime;
                ApplyValue(original, change.Value);
            }
        }
        return await writes.SaveChangesAsync(token);
    }

    /// <summary>仅启用已验证复合主键点查的 SonnetDB 服务端。每句不超过 242 个参数，所有类型和分块共用事务。</summary>
    private static async Task<int> SaveNativeAsync(ApplicationDbContext context, List<QueuedAttributeDelta> changes,
        CancellationToken token)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, token);
        int affected = 0;
        foreach (var group in changes.GroupBy(item => item.Value.Type))
        {
            token.ThrowIfCancellationRequested();
            string column = group.Key switch
            {
                DataType.Boolean => nameof(DataStorage.Value_Boolean),
                DataType.Long => nameof(DataStorage.Value_Long),
                DataType.Double => nameof(DataStorage.Value_Double),
                DataType.String => nameof(DataStorage.Value_String),
                DataType.DateTime => nameof(DataStorage.Value_DateTime),
                DataType.Binary => nameof(DataStorage.Value_Binary),
                DataType.Json => nameof(DataStorage.Value_Json),
                DataType.XML => nameof(DataStorage.Value_XML),
                _ => throw new InvalidOperationException("不支持的属性类型。")
            };
            foreach (var chunk in group.Chunk(48))
            {
                token.ThrowIfCancellationRequested();
                var values = new List<string>(chunk.Length);
                var parameters = new List<object>(2 + 5 * chunk.Length) { (int)DataCatalog.AttributeLatest, (int)group.Key };
                string Parameter(object value)
                {
                    var number = parameters.Count;
                    parameters.Add(value);
                    return "{" + number.ToString(CultureInfo.InvariantCulture) + "}";
                }
                foreach (var change in chunk)
                {
                    var row = change.Value;
                    values.Add("({0}," + Parameter(row.DeviceId) + "," + Parameter(row.KeyName) + ","
                        + Parameter(row.DateTime) + "," + Parameter((int)row.DataSide) + ",{1}," + Parameter(Field(row)!) + ")");
                }
                // identifier 来自固定列清单，外部的属性名和值只能作为参数。
                var sql = $"""
                    INSERT INTO "DataStorage" ("Catalog","DeviceId","KeyName","DateTime","DataSide","Type","{column}")
                    VALUES {string.Join(",", values)}
                    ON CONFLICT ("Catalog","DeviceId","KeyName") DO UPDATE
                    SET "Type" = excluded."Type", "DateTime" = excluded."DateTime", "{column}" = excluded."{column}"
                    WHERE excluded."DateTime" >= "DateTime"
                      AND ("Type" <> excluded."Type" OR "{column}" IS NULL OR "{column}" <> excluded."{column}")
                    """;
                int count = await context.Database.ExecuteSqlRawAsync(sql, parameters, token);
                // 候选已在同一次派发内排除旧值和同值。行数变化说明数据库出现并发写入，
                // 必须在提交前阻止整个批次，不能留下已成功的前面分块。
                if (count != chunk.Length)
                    throw new DbUpdateConcurrencyException("属性条件更新行数与候选数不符，回滚原批次。");
                affected += count;
            }
        }
        await transaction.CommitAsync(token);
        return affected;
    }

    /// <summary>原值和时间戳统一为持久化的 UTC 表示，二进制数据复制后再使用。</summary>
    private static AttributeLatest Copy(AttributeLatest item)
    {
        var copy = new AttributeLatest
        {
            Catalog = DataCatalog.AttributeLatest, DeviceId = item.DeviceId, KeyName = item.KeyName,
            DataSide = item.DataSide, DateTime = Utc(item.DateTime)
        };
        ApplyValue(copy, item);
        return copy;
    }

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Unspecified
        ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    /// <summary>只修改当前类型对应的值列，保留其他列和原有来源。</summary>
    private static void ApplyValue(AttributeLatest target, AttributeLatest source)
    {
        target.Type = source.Type;
        switch (source.Type)
        {
            case DataType.Boolean: target.Value_Boolean = source.Value_Boolean; break;
            case DataType.Long: target.Value_Long = source.Value_Long; break;
            case DataType.Double: target.Value_Double = source.Value_Double; break;
            case DataType.String: target.Value_String = source.Value_String; break;
            case DataType.DateTime: target.Value_DateTime = source.Value_DateTime is { } dt ? Utc(dt) : null; break;
            case DataType.Binary: target.Value_Binary = source.Value_Binary?.ToArray(); break;
            case DataType.Json: target.Value_Json = source.Value_Json; break;
            case DataType.XML: target.Value_XML = source.Value_XML; break;
            default: throw new InvalidOperationException("不支持的属性类型。");
        }
    }

    private static object? Field(AttributeLatest row) =>
        row.Type == DataType.DateTime ? row.Value_DateTime : row.ToObject();

    private static bool Same(AttributeLatest left, AttributeLatest right)
        => left.Type == right.Type && (left.Type == DataType.Binary
            ? left.Value_Binary != null && left.Value_Binary.AsSpan().SequenceEqual(right.Value_Binary)
            : Equals(Field(left), Field(right)));
}
