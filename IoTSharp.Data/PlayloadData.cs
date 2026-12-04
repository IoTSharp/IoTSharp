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
        public DateTime ts { get; set; } = DateTime.UtcNow;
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
