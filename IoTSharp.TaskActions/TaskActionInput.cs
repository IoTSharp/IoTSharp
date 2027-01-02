using IoTSharp.Extensions;
using System;

namespace IoTSharp.TaskActions
{
    public class TaskActionInput
    {
        private dynamic _DynamicOutput;
        private string _value;
        public Guid DeviceId { get; set; }
        /// <summary>由规则引擎提供的持久化归属，禁止从节点输入反序列化。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid TenantId { get; init; }
        /// <summary>规则所属客户，独立于节点传入的数据。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid CustomerId { get; init; }
        /// <summary>逐点回执的稳定节点动作标识，供执行器传给支持幂等的下游。普通调用为空。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string ActionId { get; set; }
        public String ExecutorConfig { get; set; }

        public dynamic DynamicInput
        {
            get
            {
                return _DynamicOutput;
            }
            set
            {
                _DynamicOutput = value;
                _value = JsonObjectSerializer.Serialize(_DynamicOutput);
            }
        }

        public string Input
        {
            get
            {
                return _value;
            }
            set
            {
                _value = value;
                _DynamicOutput = JsonObjectSerializer.DeserializeUntyped(_value);
            }
        }
    }
}
