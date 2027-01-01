
namespace IoTSharp.Contracts
{
    public class AssetDto
    {
        /// <summary>
        /// 资产Id
        /// </summary>
        public Guid Id { get; set; }
        /// <summary>
        /// 资产名称
        /// </summary>
        public string? Name { get; set; }
        /// <summary>
        /// 资产描述
        /// </summary>
        public string? Description { get; set; }
        /// <summary>
        /// 资产类型
        /// </summary>
        public string? AssetType { get; set; }
        /// <summary>父资产标识。为空表示根资产。</summary>
        public Guid? ParentAssetId { get; set; }
        /// <summary>业务责任人的稳定引用。</summary>
        public string? BusinessOwnerReference { get; set; }
        /// <summary>维护责任人的稳定引用。</summary>
        public string? MaintenanceOwnerReference { get; set; }
        /// <summary>维护口径或维护策略的脱敏摘要。</summary>
        public string? MaintenancePolicy { get; set; }
    }
    public class AssetAddDto
    {
        /// <summary>
        /// 资产名称
        /// </summary>
        public string? Name { get; set; }
        /// <summary>
        /// 资产描述
        /// </summary>
        public string? Description { get; set; }
        /// <summary>
        /// 资产类型
        /// </summary>
        public string? AssetType { get; set; }
        /// <summary>父资产标识。为空表示根资产。</summary>
        public Guid? ParentAssetId { get; set; }
        /// <summary>业务责任人的稳定引用。</summary>
        public string? BusinessOwnerReference { get; set; }
        /// <summary>维护责任人的稳定引用。</summary>
        public string? MaintenanceOwnerReference { get; set; }
        /// <summary>维护口径或维护策略的脱敏摘要。</summary>
        public string? MaintenancePolicy { get; set; }
    }
    public class AssetRelationDto
    {
        public Guid Id { get; set; }

        /// <summary>
        /// 所属资产标识。
        /// </summary>
        public Guid AssetId { get; set; }

        /// <summary>
        /// 列名
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// 描述
        /// </summary>
        public string? Description { get; set; }

        /// <summary>
        /// 设备Id
        /// </summary>
        public Guid DeviceId { get; set; }

        /// <summary>
        /// 数据类型， 是遥测， 还是属性
        /// </summary>
        public DataCatalog DataCatalog { get; set; }

        /// <summary>
        /// 对应的键名称
        /// </summary>
        public string? KeyName { get; set; }
        /// <summary>semantic-core 中的稳定点位标识。</summary>
        public string? SemanticId { get; set; }
        /// <summary>同一设备中的外设或部件标识。</summary>
        public string? ComponentKey { get; set; }
        /// <summary>点位映射版本。</summary>
        public string? MappingVersion { get; set; }
    }

    /// <summary>将设备绑定到业务资产的请求。</summary>
    public sealed class AssetDeviceBindingDto
    {
        public Guid AssetId { get; set; }
        public Guid DeviceId { get; set; }
    }
}
