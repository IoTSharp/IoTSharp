using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Extensions;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Dic = System.Collections.Generic.Dictionary<string, System.Exception>;

namespace IoTSharp.Data
{
    public static class DataExtension
    {
        /// <summary>兼容原返回约定，ok 为 true 表示未找到唯一的有效设备。</summary>
        public static (bool ok, Device device) GetDeviceByTokenWithTenantCustomer(this ApplicationDbContext context, string access_token) =>
            ResolveToken(context.Device.Include(d => d.Tenant).Include(d => d.Customer), access_token);

        /// <summary>按设备令牌验证完整归属，返回设备和所属网关。ok 为 true 表示认证失败。</summary>
        public static (bool ok, Device device) GetDeviceByToken(this ApplicationDbContext context, string access_token) =>
            ResolveToken(context.Device.Include(d => d.Owner), access_token);

        private static (bool, Device) ResolveToken(IQueryable<Device> devices, string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return (true, null);
            var matches = devices.ForAccessToken(token)
                .Select(d => new { Device = d, d.DeviceIdentity.IdentityId }).Take(2).ToList();
            return matches.Count == 1 && string.Equals(matches[0].IdentityId, token, StringComparison.Ordinal)
                ? (false, matches[0].Device) : (true, null);
        }

        /// <summary>
        /// Find a product (Product) by its ProductToken, including its Customer, Tenant and Devices.
        /// Returns (ok=true, null) when not found; (ok=false, Product) when found.
        /// </summary>
        public static (bool ok, Product Product) GetProductByToken(this ApplicationDbContext _context, string product_token)
        {
            if (string.IsNullOrWhiteSpace(product_token))
                return (true, null);

            var matches = _context.Products.AsNoTracking().Include(p => p.Customer).Include(p => p.Tenant)
                .Where(p => p.ProductToken == product_token && !p.Deleted && p.Tenant != null
                    && !p.Tenant.Deleted && p.Customer != null && !p.Customer.Deleted
                    && p.Customer.Tenant.Id == p.Tenant.Id && p.Tenant.Id != Guid.Empty && p.Customer.Id != Guid.Empty)
                .Take(2).ToList();
            if (matches.Count != 1 || matches[0].ProductToken != product_token)
                return (true, null);

            var product = matches[0];
            product.Devices = _context.Device.AsNoTracking().WithActiveOwnership()
                .Where(d => d.Product.Id == product.Id && d.TenantId == product.Tenant.Id
                    && d.CustomerId == product.Customer.Id).ToList();
            return (false, product);
        }
        /// <summary>
        /// Save Data to Device's and <typeparamref name="L"/>
        /// </summary>
        /// <typeparam name="L">Latest</typeparam>
        /// <param name="data"></param>
        /// <param name="dataSide"></param>
        /// <param name="deviceId"></param>
        /// <param name="_context"></param>
        /// <returns></returns>
        public static Task<(int ret, Dic exceptions)> SaveAsync<L>(this ApplicationDbContext _context, Dictionary<string, object> data, Guid deviceId, DataSide dataSide) where L : DataStorage, new()
            => _context.SaveAsync<L>(data, deviceId, dataSide, sourceTimestamp: null);

        /// <summary>队列属性按设备时间戳保存。可选保存委托仅在字段准备一次且全部成功后调用。</summary>
        internal static async Task<(int ret, Dic exceptions)> SaveAsync<L>(this ApplicationDbContext _context,
            Dictionary<string, object> data, Guid deviceId, DataSide dataSide, DateTime? sourceTimestamp,
            Func<ApplicationDbContext, Task<int>> saveChanges = null) where L : DataStorage, new()
        {
            //保存是会存在为空的数组进行保存的情况，此处做为空判断
            if (data.Any())
            {
                Dic exceptions;
                var changes = typeof(L) == typeof(AttributeLatest) && sourceTimestamp.HasValue
                    ? new QueuedAttributeChanges() : null;
                using (SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributePrepare))
                {
                    exceptions = _context.PreparingData<L>(data, deviceId, dataSide, sourceTimestamp, changes);
                }
                if (sourceTimestamp.HasValue && exceptions.Count != 0)
                    throw new AggregateException("属性消息存在无法保存的字段。", exceptions.Values);

                using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributeSaveChanges);
                using var commandTiming = SonnetMqProcessingMetrics.BeginAttributeSaveChanges();
                int ret = saveChanges == null ? await _context.SaveChangesAsync() : await saveChanges(_context);
                changes?.RecordSaved();
                return (ret, exceptions);
            }
            else
            {
                Dic exceptions = new Dic
                {
                    { "", new Exception("参数为空") }
                };
                return (0, exceptions);
            }
        }
        /// <summary>
        /// 准备设备数据；非服务器侧属性来源不能写入采集配置保留键。
        /// </summary>
        /// <typeparam name="L">待保存的数据类型。</typeparam>
        /// <param name="_context">用于准备待保存实体的数据库上下文。</param>
        /// <param name="data">待保存的键值数据。</param>
        /// <param name="deviceId">目标设备标识。</param>
        /// <param name="dataSide">属性来源；服务器侧来源允许专用配置入口保存保留键。</param>
        /// <returns>逐键准备错误；拒绝的保留键不会修改跟踪实体。</returns>
        public static Dic PreparingData<L>(this ApplicationDbContext _context, Dictionary<string, object> data, Guid deviceId, DataSide dataSide)
            where L : DataStorage, new()
            => _context.PreparingData<L>(data, deviceId, dataSide, sourceTimestamp: null);

        /// <summary>
        /// 为已验证同租户、无规则且每设备一条的 SonnetMQ 属性小批准备实体。
        /// 仅在本批独享的上下文中调用，返回 false 时调用方丢弃上下文，不执行保存。
        /// </summary>
        internal static async Task<bool> PrepareQueuedAttributesAsync(this ApplicationDbContext context,
            IReadOnlyCollection<PlayloadData> messages, QueuedAttributeChanges changes, CancellationToken stop)
        {
            var inputs = new Dictionary<Guid, Dictionary<string, object>>(messages.Count);
            foreach (var message in messages)
            {
                stop.ThrowIfCancellationRequested();
                var values = message.ToDictionary();
                if (values.Count == 0 || (message.DataSide != DataSide.ServerSide
                    && values.Keys.Any(IsReservedCollectionConfigurationKey)))
                    return false;
                inputs.Add(message.DeviceId, values);
            }

            var existing = await ReadQueuedAttributesAsync(context, inputs, stop);
            foreach (var message in messages)
            {
                stop.ThrowIfCancellationRequested();
                var values = inputs[message.DeviceId];
                var errors = existing.TryGetValue(message.DeviceId, out var rows)
                    ? ApplyDeviceValues(context, values, message.DeviceId, message.DataSide, message.ts, rows, changes)
                    : context.PreparingData<AttributeLatest>(values, message.DeviceId, message.DataSide, message.ts, changes);
                if (errors.Count != 0)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// 合并多键设备的范围查询。返回的设备即使没有已有行也有空字典，缺席的设备仍走原预读路径。
        /// </summary>
        private static async Task<Dictionary<Guid, Dictionary<string, AttributeLatest>>> ReadQueuedAttributesAsync(
            ApplicationDbContext context, Dictionary<Guid, Dictionary<string, object>> inputs, CancellationToken stop)
        {
            // 单键保留完整主键点查，避免为一个键读取整台设备的属性。
            var devices = inputs.Where(pair => pair.Value.Count > 1).Select(pair => pair.Key).ToArray();
            if (devices.Length < 2)
                return new();

            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributePreRead);
            // 只按设备过滤，避免按同名键跨设备扫描。多取一行判定是否截断，超限时不跟踪任何候选行。
            var limit = Math.Min(1024, 2 * devices.Sum(id => inputs[id].Count));
            var rows = await context.AttributeLatest.AsNoTracking()
                .Where(row => devices.Contains(row.DeviceId)).Take(limit + 1).ToListAsync(stop);
            if (rows.Count > limit)
                return new();

            var existing = devices.ToDictionary(id => id, _ => new Dictionary<string, AttributeLatest>(StringComparer.Ordinal));
            foreach (var row in rows)
            {
                if (inputs[row.DeviceId].ContainsKey(row.KeyName))
                    existing[row.DeviceId].Add(row.KeyName, context.AttributeLatest.Attach(row).Entity);
            }
            return existing;
        }

        /// <summary>按同一字段校验和设备时间顺序准备更新，由调用方决定何时提交。</summary>
        internal static Dic PreparingData<L>(this ApplicationDbContext _context,
            Dictionary<string, object> data, Guid deviceId, DataSide dataSide, DateTime? sourceTimestamp,
            QueuedAttributeChanges changes = null)
            where L : DataStorage, new()
        {
            var keyNames = data
                .Where(kp => kp.Key != null && kp.Value != null)
                .Where(kp => typeof(L) != typeof(AttributeLatest) || dataSide == DataSide.ServerSide
                    || !IsReservedCollectionConfigurationKey(kp.Key))
                .Select(kp => kp.Key)
                .Distinct()
                .ToList();
            var deviceData = new Dictionary<string, L>();
            if (keyNames.Count > 0)
            {
                var set = _context.Set<L>();
                var deviceRows = set.AsTracking().Where(row => row.DeviceId == deviceId);
                IEnumerable<L> matchingRows;
                using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributePreRead);
                if (typeof(L) == typeof(AttributeLatest) && _context.Database.ProviderName == "SonnetDB.EntityFrameworkCore")
                {
                    if (keyNames.Count == 1)
                    {
                        // 连同属性鉴别列和设备 ID 形成完整主键等值查询。
                        var key = keyNames[0];
                        matchingRows = deviceRows.Where(row => row.KeyName == key);
                    }
                    else
                    {
                        // 多键 IN 会跨设备扫描同名属性，保留设备索引范围，只跟踪本次命中的行。
                        var requestedKeys = keyNames.ToHashSet(StringComparer.Ordinal);
                        var local = set.Local;
                        matchingRows = deviceRows.AsNoTracking().AsEnumerable()
                            .Where(row => requestedKeys.Contains(row.KeyName))
                            .Select(row => local.FindEntryUntyped(new object[] { row.Catalog, row.DeviceId, row.KeyName })?.Entity
                                ?? set.Attach(row).Entity);
                    }
                }
                else
                {
                    matchingRows = deviceRows.Where(row => keyNames.Contains(row.KeyName));
                }
                deviceData = matchingRows.ToDictionary(row => row.KeyName);
            }
            return ApplyDeviceValues(_context, data, deviceId, dataSide, sourceTimestamp, deviceData, changes);
        }

        /// <summary>单设备与批量预读共用逐键校验、迟到判断及新增和更新逻辑。</summary>
        private static Dic ApplyDeviceValues<L>(ApplicationDbContext _context, Dictionary<string, object> data,
            Guid deviceId, DataSide dataSide, DateTime? sourceTimestamp, Dictionary<string, L> deviceData,
            QueuedAttributeChanges changes)
            where L : DataStorage, new()
        {
            if (sourceTimestamp.HasValue)
                sourceTimestamp = ToAttributeUtc(sourceTimestamp.Value);

            Dic exceptions = new Dic();
            var catalog = GetCatalog<L>();

            foreach (var kp in data)
            {
                if (typeof(L) == typeof(AttributeLatest) && dataSide != DataSide.ServerSide
                    && IsReservedCollectionConfigurationKey(kp.Key))
                {
                    exceptions[kp.Key] = new InvalidOperationException("采集配置保留属性只允许由服务器侧专用配置入口更新。");
                    continue;
                }

                try
                {
                    if (kp.Key != null && kp.Value != null)
                    {
                        if (deviceData.TryGetValue(kp.Key, out var tx))
                        {
                            // 旧上报只跳过已更新的键，同一时间戳沿用队列顺序，规则仍处理原始消息。
                            if (typeof(L) == typeof(AttributeLatest) && sourceTimestamp.HasValue
                                && sourceTimestamp.Value < ToAttributeUtc(tx.DateTime))
                            {
                                if (changes != null)
                                    changes.Older++;
                                continue;
                            }

                            if (changes != null && tx is AttributeLatest attribute && sourceTimestamp.HasValue)
                            {
                                changes.Apply(attribute, kp, dataSide, sourceTimestamp.Value);
                                continue;
                            }

                            tx.FillKVToMe(kp);
                            tx.DateTime = sourceTimestamp ?? DateTime.UtcNow;
                            if (!sourceTimestamp.HasValue)
                                _context.Set<L>().Update(tx).State = EntityState.Modified;
                        }
                        else
                        {
                            var t2 = new L { DateTime = sourceTimestamp ?? DateTime.UtcNow, DeviceId = deviceId, KeyName = kp.Key, DataSide = dataSide };
                            t2.Catalog = catalog;
                            _context.Set<L>().Add(t2);
                            t2.FillKVToMe(kp);
                            deviceData.Add(kp.Key, t2);
                            if (changes != null)
                                changes.Inserted++;
                        }
                    }
                    else
                    {
                        exceptions.Add($"Key:{kp.Key}", new Exception("Key is null or value is null"));
                    }
                }
                catch (Exception ex)
                {
                    exceptions.Add(kp.Key, ex);
                }
            }
            return exceptions;
        }

        /// <summary>与遥测写入保持相同的时间约定，未标时区的历史值按 UTC 解释。</summary>
        private static DateTime ToAttributeUtc(DateTime timestamp)
            => timestamp.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
                : timestamp.ToUniversalTime();

        /// <summary>
        /// 准备产品属性定义对应的设备数据；缺少明确服务器侧来源的列表不能写入配置保留键。
        /// </summary>
        /// <typeparam name="L">待保存的数据类型。</typeparam>
        /// <param name="_context">用于准备待保存实体的数据库上下文。</param>
        /// <param name="attributes">产品属性定义列表。</param>
        /// <param name="deviceId">目标设备标识。</param>
        /// <returns>逐键准备错误；普通属性继续按原有规则准备。</returns>
        public static Dic PreparingData<L>(this ApplicationDbContext _context, List<ProductData> attributes, Guid deviceId)
         where L : DataStorage, new()
        {
            Dic exceptions = new Dic();
            var keyNames = attributes
                .Where(kp => kp.KeyName != null)
                .Where(kp => !IsReservedCollectionConfigurationKey(kp.KeyName))
                .Select(kp => kp.KeyName)
                .Distinct()
                .ToList();
            var deviceData = keyNames.Count == 0
                ? new Dictionary<string, L>()
                : _context.Set<L>()
                    .Where(tx => tx.DeviceId == deviceId && keyNames.Contains(tx.KeyName))
                    .ToDictionary(tx => tx.KeyName);
            var catalog = GetCatalog<L>();

            foreach (var kp in attributes)
            {
                if (IsReservedCollectionConfigurationKey(kp.KeyName))
                {
                    exceptions[kp.KeyName] = new InvalidOperationException("采集配置保留属性只允许由服务器侧专用配置入口更新。");
                    continue;
                }

                try
                {
                    if (deviceData.TryGetValue(kp.KeyName, out var tx))
                    {
                        tx.DateTime = DateTime.UtcNow;
                        _context.Set<L>().Update(tx).State = EntityState.Modified;
                    }
                    else
                    {
                        var t2 = new L() { DateTime = DateTime.UtcNow, DeviceId = deviceId, KeyName = kp.KeyName };
                        t2.Catalog = catalog;
                        _context.Set<L>().Add(t2);
                        deviceData.Add(kp.KeyName, t2);
                    }

                }
                catch (Exception ex)
                {
                    exceptions.Add(kp.KeyName, ex);
                }
            }
            return exceptions;
        }

        /// <summary>
        /// 识别由控制面维护的三个采集配置保留键，避免大小写变化绕过写入边界。
        /// </summary>
        /// <param name="key">待核对的属性键。</param>
        /// <returns>是否为采集配置正文、版本或更新时间键。</returns>
        internal static bool IsReservedCollectionConfigurationKey(string key)
            => string.Equals(key, Constants._EdgeCollectionConfig, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, Constants._EdgeCollectionConfigVersion, StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, Constants._EdgeCollectionConfigUpdatedAt, StringComparison.OrdinalIgnoreCase);

        private static DataCatalog GetCatalog<L>() where L : DataStorage, new()
        {
            return typeof(L) == typeof(AttributeLatest) ? DataCatalog.AttributeLatest
                : typeof(L) == typeof(TelemetryLatest) ? DataCatalog.TelemetryLatest
                : DataCatalog.None;
        }

        public static object JsonNodeToObject(this JsonNode node)
        {
            return node.ToClrObject();
        }
        public static void FillKVToMe<T>(this T tdata, KeyValuePair<string, object> kp) where T : IDataStorage
        {
            var tc = Type.GetTypeCode(kp.Value.GetType());

            switch (tc)
            {
                case TypeCode.Boolean:
                    tdata.Type = DataType.Boolean;
                    tdata.Value_Boolean = (bool)kp.Value;
                    break;
                case TypeCode.Single:
                    tdata.Type = DataType.Double;
                    tdata.Value_Double = double.Parse(kp.Value.ToString(), System.Globalization.NumberStyles.Float);
                    break;
                case TypeCode.Double:
                case TypeCode.Decimal:
                    tdata.Type = DataType.Double;
                    tdata.Value_Double = (double)kp.Value;
                    break;

                case TypeCode.Int16:
                case TypeCode.Int32:
                case TypeCode.Int64:
                case TypeCode.UInt16:
                case TypeCode.UInt32:
                case TypeCode.UInt64:
                case TypeCode.Byte:
                case TypeCode.SByte:
                    tdata.Type = DataType.Long;
                    tdata.Value_Long = (Int64)Convert.ChangeType(kp.Value, TypeCode.Int64);
                    break;
                case TypeCode.String:
                case TypeCode.Char:
                    tdata.Type = DataType.String;
                    tdata.Value_String = (string)kp.Value;
                    break;
                case TypeCode.DateTime:
                    tdata.Type = DataType.DateTime;
                    tdata.Value_DateTime = ((DateTime)kp.Value);
                    break;
                case TypeCode.DBNull:
                case TypeCode.Empty:
                    break;
                case TypeCode.Object:
                default:
                    if (kp.Value.GetType() == typeof(byte[]))
                    {
                        tdata.Type = DataType.Binary;
                        tdata.Value_Binary = (byte[])kp.Value;
                    }
                    else if (kp.Value.GetType() == typeof(System.Xml.XmlDocument))
                    {
                        tdata.Type = DataType.XML;
                        tdata.Value_XML = ((System.Xml.XmlDocument)kp.Value).InnerXml;
                    }
                    else if (kp.Value.GetType() == typeof(System.Text.Json.JsonElement))
                    {
                        var kvx = kp.Value as System.Text.Json.JsonElement?;
                        if (kvx.HasValue)
                        {
                            switch (kvx.Value.ValueKind)
                            {
                                case System.Text.Json.JsonValueKind.Undefined:
                                case System.Text.Json.JsonValueKind.Object:
                                    break;
                                case System.Text.Json.JsonValueKind.Array:
                                    break;
                                case System.Text.Json.JsonValueKind.String:
                                    tdata.Type = DataType.String;
                                    tdata.Value_String = kvx.Value.GetString();
                                    break;
                                case System.Text.Json.JsonValueKind.Number:
                                    tdata.Type = DataType.Double;
                                    tdata.Value_Double = kvx.Value.GetDouble();
                                    break;
                                case System.Text.Json.JsonValueKind.True:
                                case System.Text.Json.JsonValueKind.False:
                                    tdata.Type = DataType.Boolean;
                                    tdata.Value_Boolean = kvx.Value.GetBoolean();
                                    break;
                                case System.Text.Json.JsonValueKind.Null:
                                    break;
                                default:
                                    break;
                            }
                        }
                    }
                    else
                    {
                        tdata.Type = DataType.Json;
                        tdata.Value_Json = JsonObjectSerializer.Serialize(kp.Value);
                    }
                    break;
            }
        }
        public static string ToFieldName(this DataType _datatype)
        {
            string _fieldname = "";
            switch (_datatype)
            {
                case DataType.Boolean:
                    _fieldname = "value_boolean";
                    break;
                case DataType.String:
                    _fieldname = "value_string";
                    break;
                case DataType.Long:
                    _fieldname = "value_long";
                    break;
                case DataType.Double:
                    _fieldname = "value_double";
                    break;
                case DataType.Json:
                    _fieldname = "value_string";
                    break;
                case DataType.XML:
                    _fieldname = "value_string";
                    break;
                case DataType.Binary:
                    _fieldname = "value_string";
                    break;
                case DataType.DateTime:
                    _fieldname = "value_datetime";
                    break;
                default:
                    break;
            }
            return _fieldname;
        }

        public static void AttachValue(this TelemetryDataDto telemetry, DataType datatype, object _value)
        {
            telemetry.DataType = datatype;
            switch (datatype)
            {
                case DataType.Boolean:
                    telemetry.Value = (bool)_value;
                    break;
                case DataType.String:
                    telemetry.Value = (string)_value;
                    break;
                case DataType.Long:
                    telemetry.Value = (long)_value;
                    break;
                case DataType.Double:
                    telemetry.Value = (double)_value;
                    break;
                case DataType.Json:
                case DataType.XML:
                    telemetry.Value = (string)_value;
                    break;
                case DataType.Binary:
                    telemetry.Value = Hex.HexToBytes((string)_value);
                    break;
                case DataType.DateTime:
                    telemetry.Value = (DateTime)_value;
                    break;
                default:
                    break;
            }
        }
        public static object ToObject(this IDataStorage kxv)
        {
            object obj = null;
            if (kxv != null)
            {
                switch (kxv.Type)
                {
                    case DataType.Boolean:
                        obj = kxv.Value_Boolean;
                        break;
                    case DataType.String:
                        obj = kxv.Value_String;
                        break;
                    case DataType.Long:
                        obj = kxv.Value_Long;
                        break;
                    case DataType.Double:
                        obj = kxv.Value_Double;
                        break;
                    case DataType.Json:
                        obj = kxv.Value_Json;
                        break;
                    case DataType.XML:
                        obj = kxv.Value_XML;
                        break;
                    case DataType.Binary:
                        obj = kxv.Value_Binary;
                        break;
                    case DataType.DateTime:
                        obj = kxv.DateTime;
                        break;
                    default:
                        break;
                }
            }
            return obj;
        }

    }
}
