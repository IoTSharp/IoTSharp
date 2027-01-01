using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;

namespace IoTSharp.Dtos
{
    public class DeviceDetailDto
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        /// <summary>
        /// 设备名称
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// 设备类型
        /// </summary>
        public DeviceType DeviceType { get; set; }

        /// <summary>
        /// 超时时间 秒数 
        /// </summary>
        public int Timeout { get; set; }
        /// <summary>
        /// 所有者
        /// </summary>
        public Gateway Owner { get; set; }

        /// <summary>
        /// 拥有者显示名称。网关子设备显示网关名称，产品认证设备显示产品名称。
        /// </summary>
        public string OwnerName { get; set; }

        /// <summary>
        /// 拥有者类型。
        /// </summary>
        public string OwnerType { get; set; }


        public IdentityType IdentityType { get; set; }


        public string IdentityValue { get; set; }
        public string IdentityId { get; set; }
        /// <summary>
        /// 旧版活跃标记。仅保留兼容，不作为控制台在线状态展示。
        /// </summary>
        public bool Active { get; set; }
        /// <summary>
        /// 是否收到过活跃状态观测，用于区分 false 与未知。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool ActiveObserved { get; set; }
        /// <summary>
        /// 旧版最后活跃时间。仅保留兼容，不作为控制台在线状态展示。
        /// </summary>
        public DateTime? LastActivityDateTime { get; set; }
        /// <summary>
        /// 是否在线
        /// </summary>
        /// <summary>连接状态，缺少有效快照时为空。</summary>
        public bool? Connected { get; set; }
        /// <summary>
        /// 最后上线时间
        /// </summary>
        public DateTime? LastConnectDateTime { get; set; }
        /// <summary>
        /// 最后离线时间
        /// </summary>
        public DateTime? LastDisconnectDateTime { get; set; }
        /// <summary>
        /// 按接入方式和活动窗口推导的业务在线状态。
        /// </summary>
        public bool? Online { get; set; }
        /// <summary>
        /// 业务在线状态的判定依据。
        /// </summary>
        public DeviceOnlineReason OnlineReason { get; set; }
        /// <summary>
        /// 业务在线状态的中文判定依据。
        /// </summary>
        public string OnlineReasonText { get; set; }
        /// <summary>
        /// 业务在线状态对应的观测时间。
        /// </summary>
        public DateTime? OnlineObservedAtDateTime { get; set; }
        public string TenantName { get; set; }
        public string CustomerName { get; set; }
        public Guid TenantId { get; set; }
        public Guid CustomerId { get; set; }

        /// <summary>
        /// 设备绑定的产品模板标识。产品定义能力，设备只引用该模板。
        /// </summary>
        public Guid? ProductId { get; set; }

        /// <summary>
        /// 设备绑定的产品模板名称。
        /// </summary>
        public string ProductName { get; set; }

        /// <summary>
        /// 设备绑定的业务资产标识。
        /// </summary>
        public Guid? AssetId { get; set; }

        /// <summary>
        /// 设备绑定的业务资产名称。
        /// </summary>
        public string AssetName { get; set; }

        /// <summary>
        /// 状态属性最近一次被平台接收的时间。
        /// </summary>
        public DateTime? StateObservedAtDateTime { get; set; }

        /// <summary>
        /// 设备状态合同 v1 的归一化快照。
        /// </summary>
        public DeviceStateDto State { get; set; }
    }
}
