using IoTSharp.Data;
using SonnetDB.Data;
using DataType = IoTSharp.Contracts.DataType;

namespace IoTSharp.Storage;

public partial class SonnetDBStorage
{
    /// <summary>同名数值沿用已有数值提升规则。其余冲突只允许映射一次，不能覆盖不兼容的后缀列。</summary>
    private static string? ResolveFieldName(string name, DataType incoming, MeasurementSchemaInfo? schema,
        Dictionary<string, DataType>? pending = null)
    {
        bool Lookup(string key, out DataType? type)
        {
            if (schema != null && schema.Columns.TryGetValue(key, out var column))
            {
                type = column.DataType;
                return column.Role == ColumnRole.Field;
            }
            type = pending != null && pending.TryGetValue(key, out var planned) ? planned : null;
            return true;
        }

        if (!Lookup(name, out var existing))
            return null;
        if (existing == null || existing == incoming
            || (existing is DataType.Long or DataType.Double && incoming is DataType.Long or DataType.Double))
            return name;
        var suffix = incoming switch
        {
            DataType.String => "_string",
            DataType.Long => "_long",
            DataType.Double => "_double",
            DataType.Boolean => "_boolean",
            _ => throw new InvalidOperationException("遥测指标无对应的存储类型。")
        };
        var alternate = name + suffix;
        return Lookup(alternate, out var target) && (target == null || target == incoming) ? alternate : null;
    }

    /// <summary>只比较实际有值的字段，空占位符不应阻止其他指标使用后缀列。</summary>
    private static bool HasExplicitField(IReadOnlyList<TelemetryData> fields, string name)
        => fields.Any(f => string.Equals(f.KeyName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>独立审计按设备复用只读 DESCRIBE 的列定义，与启动核验共用物理列映射。</summary>
    internal static Func<PlayloadData, PlayloadData> CreateVerificationProjection(
        IEnumerable<(string Name, string Role, string Type)> columns)
    {
        var schema = new MeasurementSchemaInfo(columns.Select(c => new ColumnInfo(c.Name,
            c.Role switch
            {
                "field" => ColumnRole.Field,
                "tag" => ColumnRole.Tag,
                _ => throw new InvalidDataException("未知的测量列角色。")
            }, ToIoTSharpDataType(c.Type))));
        return message => ProjectForVerification(message, schema);
    }

    /// <summary>以真实列定义生成核验视图。保持设备、原始毫秒和摄取键，绝不修改原队列消息。</summary>
    private static PlayloadData ProjectForVerification(PlayloadData message, MeasurementSchemaInfo schema)
    {
        if (!TryGetVerificationFields(message, out var fields))
            return message;
        Dictionary<string, object>? mapped = null;
        foreach (var field in fields)
        {
            var key = field.KeyName;
            var name = ResolveFieldName(key, ToFieldDataType(field.Type), schema);
            if (name == null || !schema.Fields.ContainsKey(name))
                throw new InvalidDataException("核验消息没有对应的有效测量列。");
            if (name == key)
                continue;
            if (HasExplicitField(fields, name))
                throw new InvalidDataException("核验消息的类型后缀与原字段冲突。");
            mapped ??= new(message.MsgBody, StringComparer.Ordinal);
            mapped[name] = message.MsgBody[key];
            mapped.Remove(key);
        }
        return mapped == null ? message : new PlayloadData
        {
            DeviceId = message.DeviceId, ts = message.ts, IngestionKey = message.IngestionKey,
            DataSide = message.DataSide, DataCatalog = message.DataCatalog, MsgBody = mapped
        };
    }

    /// <summary>一个回执编码窗口内按设备记录新列的首个类型。未确认的推断只在本窗口生效。</summary>
    internal sealed class ReceiptFieldMap(SonnetDBStorage? storage) : IDisposable
    {
        private readonly Dictionary<Guid, MeasurementSchemaInfo?> _schemas = [];
        private readonly Dictionary<Guid, Dictionary<string, DataType>> _pending = [];
        private SndbConnection? _connection;

        /// <summary>从已缓存或只读查询的真实列定义选择目标，保持消息原文及规则指纹不变。</summary>
        internal void Apply(PlayloadData message, List<TelemetryData> fields, int index)
        {
            var device = message.DeviceId;
            if (!_schemas.TryGetValue(device, out var schema))
            {
                if (storage != null)
                {
                    var measurement = storage.GetMeasurement(device);
                    schema = storage.TryGetCachedSchema(measurement, out var cached)
                        ? cached : storage.TryLoadSchema(_connection ??= storage.OpenConnection(), measurement);
                }
                _schemas.Add(device, schema);
            }
            _pending.TryGetValue(device, out var pending);
            foreach (var field in fields)
            {
                var type = ToFieldDataType(field.Type);
                var original = field.KeyName;
                var name = ResolveFieldName(original, type, schema, pending);
                if (name == null || (name != original && HasExplicitField(fields, name)))
                    throw new TelemetryFieldConflictException(index, device, original, "type_mismatch");
                if (schema == null || !schema.Fields.ContainsKey(name))
                {
                    if (pending == null)
                    {
                        pending = new(StringComparer.Ordinal);
                        _pending.Add(device, pending);
                        // 不能将本次新列提前记为已写入，下个窗口重新读取实际定义。
                        if (storage != null && schema != null)
                            storage._schemas.TryRemove(storage.GetMeasurement(device), out _);
                    }
                    pending.TryAdd(name, type);
                }
                field.KeyName = name;
            }
        }

        public void Dispose() => _connection?.Dispose();
    }
}
