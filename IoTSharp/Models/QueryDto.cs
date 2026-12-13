using System;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace IoTSharp.Controllers.Models
{
    public class QueryDto
    {
        /// <summary>
        /// 当前页开始行
        /// </summary>
        public int Offset { get; set; } = 0;
        /// <summary>
        /// 页行数。兼容旧客户端将空列表的页大小写为 0 的请求，并归一化为默认页大小。
        /// </summary>
        private int _limit = 10;

        /// <summary>
        /// 页行数。
        /// </summary>
        public int Limit
        {
            get => _limit;
            set => _limit = value < 1 ? 10 : value;
        }
        /// <summary>
        /// 名称 用于模糊查询
        /// </summary>
        public string Name { get; set; }
    }

    public class AssetEntityParam : QueryDto
    {
        public Guid Id { get; set; }
    }


    public class AlarmParam : QueryDto
    {
        public Guid? OriginatorId { get; set; }
        public int Serverity { get; set; } = -1;
        public int AlarmStatus { get; set; } = -1;
        public DateTime[] ClearDateTime { get; set; }
        public DateTime[] StartDateTime { get; set; }
        public int OriginatorType { get; set; } = -1;


        public DateTime[] EndDateTime { get; set; }
        public DateTime[] AckDateTime { get; set; }

        public string AlarmType { get; set; }
    }
    public class DeviceParam : QueryDto
    {

        public Guid customerId { get; set; }

        public Guid ruleId { get; set; }

        public bool OnlyActive { get; set; }

        public bool OnlyConnected { get; set; }

        /// <summary>
        /// 按接入方式和活动窗口筛选业务在线设备。
        /// </summary>
        public bool OnlyOnline { get; set; }

    }

    public class RulePageParam : QueryDto
    {

        public string Creator { get; set; }
        public DateTime[] CreatTime { get; set; }
    }

    public class EventParam : QueryDto
    {
        /// <summary>
        /// 规则链 ID。旧页面未选择规则时可能提交空字符串，空字符串按未筛选处理。
        /// </summary>
        [JsonConverter(typeof(EmptyStringNullableGuidConverter))]
        public Guid? RuleId { get; set; }
        public string CreatorName { get; set; }

        public Guid? Creator { get; set; }
        public DateTime[] CreatTime { get; set; }
    }

    /// <summary>
    /// 读取允许为空字符串的可空 Guid 查询参数。
    /// </summary>
    public sealed class EmptyStringNullableGuidConverter : JsonConverter<Guid?>
    {
        /// <summary>
        /// 将 JSON 中的 null、空字符串或有效 Guid 读取为可空 Guid。
        /// </summary>
        public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.String)
            {
                var value = reader.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }

                if (Guid.TryParse(value, out var id))
                {
                    return id;
                }
            }

            throw new JsonException("RuleId must be a GUID or an empty string.");
        }

        /// <summary>
        /// 将可空 Guid 写为标准字符串或 null。
        /// </summary>
        public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
            {
                writer.WriteStringValue(value.Value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }
    public class DictionaryParam : QueryDto
    {
        public string DictionaryName { get; set; }
        public int DictionaryGroupId { get; set; }
    }

    /// <summary>
    /// 租户的客户查询
    /// </summary>
    public class CustomerParam : QueryDto
    {
        /// <summary>
        /// 租户ID
        /// </summary>
        public Guid tenantId { get; set; }
    }
    /// <summary>
    /// 客户的用户查询
    /// </summary>
    public class UserQueryDto : QueryDto
    {
        /// <summary>
        /// 客户ID
        /// </summary>
        public Guid CustomerId { get; set; }
    }




}
