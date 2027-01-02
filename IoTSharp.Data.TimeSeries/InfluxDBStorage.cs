using InfluxDB.Client;
using InfluxDB.Client.Api.Domain;
using InfluxDB.Client.Core.Flux.Domain;
using InfluxDB.Client.Writes;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web;

namespace IoTSharp.Storage
{

    public class InfluxDBStorage : IStorage
    {
        private readonly AppSettings _appSettings;
        private readonly ILogger _logger;
        private readonly IServiceScope scope;
        private readonly ObjectPool<InfluxDBClient> _taospool;
        private readonly string? _org;
        private readonly string? _bucket;
        private readonly string? _token;
        private readonly string? _latest;

        public InfluxDBStorage(ILogger<InfluxDBStorage> logger, IServiceScopeFactory scopeFactor
           , IOptions<AppSettings> options, ObjectPool<InfluxDBClient> taospool
            )
        {
            _appSettings = options.Value;
            _logger = logger;
            scope = scopeFactor.CreateScope();
            _taospool = taospool;
            Uri uri = new Uri(_appSettings.ConnectionStrings["TelemetryStorage"]);
            string leftPart = uri.GetLeftPart(UriPartial.Path);
            NameValueCollection nameValueCollection = HttpUtility.ParseQueryString(uri.Query);
            _org = nameValueCollection.Get("org");
            _bucket = nameValueCollection.Get("bucket");
            _token = nameValueCollection.Get("token");
            _latest = NormalizeLatest(nameValueCollection.Get("latest"));
            //string logLevel = nameValueCollection.Get("logLevel");
            //string timeout = nameValueCollection.Get("timeout");
            //string readWriteTimeout = nameValueCollection.Get("readWriteTimeout");
        }


        public Task<List<TelemetryDataDto>> GetTelemetryLatest(Guid deviceId)
        {
            InfluxDBClient _taos = _taospool.Get();
            var query = _taos.GetQueryApi();
            var v = query.QueryAsync(@$"	
from(bucket: {FluxString(_bucket)})
|> range(start: {_latest})
  |> filter(fn: (r) => r[""_measurement""] == ""TelemetryData"")
  |> filter(fn: (r) => r[""DeviceId""] == ""{deviceId}"")
  |> last()");

            _taospool.Return(_taos);
            return FluxToDtoAsync(v);
        }

        public Task<List<TelemetryDataDto>> GetTelemetryLatest(Guid deviceId, string keys)
        {
            InfluxDBClient _taos = _taospool.Get();
            var query = _taos.GetQueryApi();
            if (string.IsNullOrWhiteSpace(keys)) return GetTelemetryLatest(deviceId);
            var fieldFilter = BuildFieldFilter(keys);
            var v = query.QueryAsync(@$"	
from(bucket: {FluxString(_bucket)})
|> range(start: {_latest})
|> filter(fn: (r) => r[""_measurement""] == ""TelemetryData"")
|> filter(fn: (r) => r[""DeviceId""] == ""{deviceId}"")
|> filter(fn: (r) => {fieldFilter})
|> group(columns: [""_field""])
|> last()");
            _taospool.Return(_taos);
            return FluxToDtoAsync(v);

        }



        private async Task<List<TelemetryDataDto>> FluxToDtoAsync(Task<List<FluxTable>> v)
        {
            List<TelemetryDataDto> dt = new List<TelemetryDataDto>();
            (await v)?.ForEach(ft =>
            {
                ft.Records.ForEach(fr =>
                {
                    var _frtype = ft.Columns.Find(fv => fv.Label == "_value")?.DataType;
                    if (_frtype != null)
                    {
                        var dt_iot_type = InfluxTypeToIoTSharpType(_frtype);
                        dt.Add(new TelemetryDataDto()
                        {
                            KeyName = fr.GetField(),
                            DateTime = fr.GetTimeInDateTime().GetValueOrDefault(),
                            Value = fr.GetValue(),
                            DataType = dt_iot_type
                        });
                    }

                });
            });
            return dt;
        }
        Contracts.DataType InfluxTypeToIoTSharpType(string _itype)
        {
            Contracts.DataType data = DataType.String;
            switch (_itype)
            {
                case "long":
                    data = DataType.Long;
                    break;
                case "double":
                    data = DataType.Double;
                    break;
                case "boolean":
                case "bool":
                    data = DataType.Boolean;
                    break;
                case "dateTime:RFC3339":
                    data = DataType.DateTime;
                    break;
                case "string":
                default:
                    data = DataType.String;
                    break;
            }
            return data;
        }


        /// <summary>
        /// 加载遥测数据
        /// </summary>
        /// <param name="deviceId">设备ID</param>
        /// <param name="keys">如果为空则全部 ， 否则都好分隔</param>
        /// <param name="begin">时间开始</param>
        /// <param name="end">结束</param>
        /// <param name="every">数据堆叠断面时间</param>
        /// <param name="aggregate">聚合方式</param>
        /// <returns></returns>
        public Task<List<TelemetryDataDto>> LoadTelemetryAsync(Guid deviceId, string keys, DateTime begin, DateTime end, TimeSpan every, Aggregate aggregate)
        {
            InfluxDBClient _taos = _taospool.Get();
            var query = _taos.GetQueryApi();
            var sb = new StringBuilder();
            sb.AppendLine(@$"from(bucket: {FluxString(_bucket)})");
            sb.AppendLine($"|> range(start: {FluxTime(begin)}, stop: {FluxTime(end)})");
            sb.AppendLine(@$"|> filter(fn: (r) => r[""_measurement""] == ""TelemetryData"")");
            sb.AppendLine(@$"|> filter(fn: (r) => r[""DeviceId""] == ""{deviceId}"")");
            if (!string.IsNullOrEmpty(keys))
            {
                sb.AppendLine($"|> filter(fn: (r) => {BuildFieldFilter(keys)})");
                sb.AppendLine(@$"|> group(columns: [""_field""])");
            }
            if (every > TimeSpan.Zero && aggregate != Aggregate.None)
            {
                sb.AppendLine($@"|> aggregateWindow(every: {(long)every.TotalMilliseconds}ms, fn: {Enum.GetName(aggregate)?.ToLower()}, createEmpty: false)");
                sb.AppendLine(@$"|> yield(name: ""{Enum.GetName(aggregate)?.ToLower()}"")");
            }
            else
            {
                sb.AppendLine(@$"|> yield()");
            }
            var v = query.QueryAsync(sb.ToString());
            _taospool.Return(_taos);
            return FluxToDtoAsync(v);
        }

        public async Task<(bool result, List<TelemetryData> telemetries)> StoreTelemetryAsync(PlayloadData msg)
        {
            bool result = false;
            List<TelemetryData> telemetries = new List<TelemetryData>(); ;
            try
            {
                List<PointData> lst = new List<PointData>();
                foreach (var kp in msg.MsgBody)
                {
                    if (kp.Value == null)
                        continue;

                    TelemetryData tdata = new TelemetryData()
                    {
                        DateTime = msg.ts,
                        DeviceId = msg.DeviceId,
                        KeyName = kp.Key,
                        Value_DateTime = DateTime.UnixEpoch
                    };
                    tdata.FillKVToMe(kp);
                    if (!IsSafeLineProtocolField(tdata))
                    {
                        _logger.LogWarning(
                            "Telemetry of {DeviceId} skipped: the field name or textual value contains unsupported line protocol characters.",
                            msg.DeviceId);
                        continue;
                    }

                    var point = PointData.Measurement(nameof(TelemetryData))
                        .Tag("DeviceId", tdata.DeviceId.ToString());
                    switch (tdata.Type)
                    {
                        case DataType.Boolean:
                            // point.Field("value_type", "value_boolean");
                            if (tdata.Value_Boolean.HasValue) point = point.Field(tdata.KeyName, tdata.Value_Boolean.Value);
                            break;
                        case DataType.String:
                            //point.Field("value_string", "value_boolean");
                            point = point.Field(tdata.KeyName, tdata.Value_String);
                            break;
                        case DataType.Long:
                            if (tdata.Value_Long.HasValue) point = point.Field(tdata.KeyName, tdata.Value_Long.Value);
                            break;
                        case DataType.Double:
                            if (tdata.Value_Double.HasValue) point = point.Field(tdata.KeyName, tdata.Value_Double.Value);
                            break;
                        case DataType.Json:
                            point = point.Field(tdata.KeyName, tdata.Value_Json);
                            break;
                        case DataType.XML:
                            point = point.Field(tdata.KeyName, tdata.Value_XML);
                            break;
                        case DataType.Binary:
                            point = point.Field(tdata.KeyName, Hex.BytesToHex(tdata.Value_Binary));
                            break;
                        case DataType.DateTime:
                            point = point.Field(tdata.KeyName, tdata.Value_DateTime.GetValueOrDefault().Subtract(new DateTime(1970, 1, 1, 0, 0, 0, 0)).TotalMilliseconds);
                            break;
                        default:
                            break;
                    }
                    if (point.HasFields())
                    {
                        point = point.Timestamp(msg.ts.ToUniversalTime(), WritePrecision.Ns);
                        lst.Add(point);
                        telemetries.Add(tdata);
                    }
                }

                if (lst.Count == 0)
                    return (false, telemetries);
                var client = _taospool.Get();
                try
                {
                    await client.GetWriteApiAsync().WritePointsAsync(lst);
                    result = true;
                }
                finally
                {
                    _taospool.Return(client);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"{msg.DeviceId}数据处理失败{ex.Message} {ex.InnerException?.Message} ");
            }
            return (result, telemetries);
        }

        /// <summary>验证遥测字段是否能安全进入 InfluxDB line protocol。</summary>
        internal static bool IsSafeLineProtocolField(TelemetryData telemetry)
        {
            if (!IsSafeLineProtocolFieldName(telemetry.KeyName))
                return false;

            return telemetry.Type switch
            {
                DataType.String => IsSafeLineProtocolTextValue(telemetry.Value_String),
                DataType.Json => IsSafeLineProtocolTextValue(telemetry.Value_Json),
                DataType.XML => IsSafeLineProtocolTextValue(telemetry.Value_XML),
                _ => true
            };
        }

        /// <summary>拒绝客户端不会正确编码的 field name 字符。</summary>
        internal static bool IsSafeLineProtocolFieldName(string? fieldName)
            => !string.IsNullOrEmpty(fieldName)
                && fieldName.IndexOf('\\') < 0
                && fieldName.IndexOf('\r') < 0
                && fieldName.IndexOf('\n') < 0;

        /// <summary>拒绝会突破 line protocol 行边界的文本值。</summary>
        internal static bool IsSafeLineProtocolTextValue(string? value)
            => value is null || (value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0);

        /// <summary>生成 Flux 字符串字面量，避免测点名或配置名改变查询语义。</summary>
        internal static string FluxString(string? value)
            => $"\"{(value ?? string.Empty).Replace("\\", "\\\\", StringComparison.Ordinal)
                // 原始反斜杠先转义，再将美元符编码为字节，防止 Flux 把字段名解析为插值表达式。
                .Replace("$", "\\x24", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal)
                .Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal)}\"";

        /// <summary>用固定格式生成时间字面量，避免本地化格式影响 Flux 解析。</summary>
        private static string FluxTime(DateTime value)
            => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

        /// <summary>限制配置中的相对时间为简单持续时间，非法值回退到默认观察窗口。</summary>
        private static string NormalizeLatest(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 32 || value[0] != '-')
                return "-72h";
            return value.All(c => char.IsAsciiDigit(c) || c is '-' or '+' or '.' or 's' or 'm' or 'h' or 'd' or 'w')
                ? value : "-72h";
        }

        /// <summary>将逗号或分号分隔的测点名编码为固定数量的 Flux 比较项。</summary>
        internal static string BuildFieldFilter(string keys)
        {
            var fields = keys.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(key => key.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Take(256)
                .Select(FluxString)
                .ToArray();
            return fields.Length == 0 ? "false" : string.Join(" or ", fields.Select(field => $"r[\"_field\"] == {field}"));
        }

        public Task<bool> CheckTelemetryStorage()
        {
            return Task.FromResult(true);
        }
    }
}
