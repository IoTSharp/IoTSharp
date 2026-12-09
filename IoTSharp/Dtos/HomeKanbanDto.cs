using Microsoft.AspNetCore.Identity;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Json.Serialization;

namespace IoTSharp.Dtos
{
    public class HomeKanbanDto
    {

        public int EventCount { get; set; }
        /// <summary>在线设备数，查询失败或状态未知时为空。</summary>
        public int? OnlineDeviceCount { get; set; }
        /// <summary>属性数据条数，查询失败或状态未知时为空。</summary>
        public int? AttributesDataCount { get; set; }
        public int DeviceCount { get; set; }
        [JsonInclude]
        public int AlarmsCount { get; internal set; }
        public int UserCount { get; set; }
        [JsonInclude]
        public int ProductCount { get; internal set; }
        [JsonInclude]
        public int RulesCount { get; internal set; }
    }
}
