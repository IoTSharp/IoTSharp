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
        /// <summary>在线设备状态中最新一条服务端观测的 UTC 时间。</summary>
        public DateTime? OnlineDeviceSnapshotUtc { get; set; }
        /// <summary>在线设备统计的来源，取值为 database、cache、stale-cache 或 unknown。</summary>
        public string OnlineDeviceCountSource { get; set; } = "unknown";
        /// <summary>在线设备统计的新鲜度，取值为 fresh、stale 或 unknown。</summary>
        public string OnlineDeviceCountFreshness { get; set; } = "unknown";
        /// <summary>读取在线设备统计的 UTC 时间，缓存回退时保留上次成功读取时间。</summary>
        public DateTime? OnlineDeviceCountReadAtUtc { get; set; }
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
