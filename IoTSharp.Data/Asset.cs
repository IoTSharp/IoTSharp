using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace IoTSharp.Data
{
    public class Asset
    {
        [Key]
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>
        /// 父资产标识。为空表示根资产。
        /// </summary>
        public Guid? ParentAssetId { get; set; }

        /// <summary>
        /// 父资产导航属性。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public Asset ParentAsset { get; set; }

        /// <summary>
        /// 子资产集合。
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<Asset> ChildAssets { get; set; } = new();

        public string Name { get; set; }
        public string Description { get; set; }
        public string AssetType { get; set; }

        /// <summary>
        /// 业务责任人的稳定引用。仓库不保存账号凭据。
        /// </summary>
        public string BusinessOwnerReference { get; set; }

        /// <summary>
        /// 维护责任人的稳定引用。仓库不保存账号凭据。
        /// </summary>
        public string MaintenanceOwnerReference { get; set; }

        /// <summary>
        /// 维护口径或维护策略的脱敏摘要。
        /// </summary>
        public string MaintenancePolicy { get; set; }

        /// <summary>
        /// 资产关联的设备数据点。关系记录保存设备运行数据映射，资产本身不承载设备运行状态。
        /// </summary>
        public List<AssetRelation> OwnedAssets { get; set; } = new();
        public Customer Customer { get; set; }
        public Tenant Tenant { get; set; }
        public bool Deleted { get; set; }
    }
}
