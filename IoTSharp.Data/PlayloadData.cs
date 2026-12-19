using IoTSharp.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace IoTSharp.Data
{
    public class PlayloadData
    {
        private DateTime _timestamp = DateTime.UtcNow;

        /// <summary>保留缺省时间的旧行为，同时让需要稳定时间的回执路径识别缺失字段。</summary>
        public DateTime ts
        {
            get => _timestamp;
            set
            {
                _timestamp = value;
                HasExplicitTimestamp = true;
            }
        }

        [JsonIgnore]
        internal bool HasExplicitTimestamp { get; private set; }
        public Guid DeviceId { get; set; }
        public Dictionary<string, object> MsgBody { get; set; }
        public DataSide DataSide { get; set; }
        public DataCatalog DataCatalog { get; set; }

        /// <summary>
        /// 由 SonnetMQ 消费者赋予的稳定摄取身份。该值只用于存储重试去重，不参与外部消息合同。
        /// </summary>
        [JsonIgnore]
        public string IngestionKey { get; set; }

        /// <summary>表示本次消费命中了已经完成的同一摄取身份。</summary>
        [JsonIgnore]
        public bool StorageAlreadyCommitted { get; set; }

        /// <summary>表示消息来自 telemetry 恢复主题，需要执行摄取身份核验。</summary>
        [JsonIgnore]
        public bool IsRecoveryReplay { get; set; }

    }
}
