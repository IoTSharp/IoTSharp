using IoTSharp.Contracts;
using IoTSharp.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace IoTSharp.Dtos
{
    public class DevicePostDto
    {
        public string Name { get; set; }
        public DeviceType DeviceType { get; set; }

        public int Timeout { get; set; }
        public IdentityType IdentityType { get; set; }

        public Guid? ProductId { get; set; }

        /// <summary>
        /// 可选的业务资产标识。创建时必须属于当前租户和客户。
        /// </summary>
        public Guid? AssetId { get; set; }
    }
    public class DevicePostProductDto
    {
        public string Name { get; set; }
    }
}
