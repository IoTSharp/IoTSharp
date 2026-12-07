using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
namespace IoTSharp.McpTools
{
    public record MCPDeviceDto(string Name, Guid Id, DeviceType DeviceType);

    [McpServerToolType]
    public sealed class DeviceTool
    {
        private readonly ApplicationDbContext _context;
        private readonly ILogger<DeviceTool> _logger;


        public DeviceTool(ApplicationDbContext context, ILogger<DeviceTool> logger, IServiceScopeFactory scopeFactor)
        {
            _context = context;
            _logger = logger;


        }
        [McpServerTool, Description("Echoes the input back to the client.")]
        public string echo(McpServer _server, string message)
        {
            return $"hello, you client name is :{_server.ClientInfo.Name}  version is: {_server.ClientInfo.Version}, you input message is \"{message}\".";
        }
        /// <summary>
        /// Get the list of sub-devices.
        /// </summary>
        /// <returns></returns>
        [McpServerTool(Name = "DevicesList"), Description("Get the list of  devices.")]
        public List<MCPDeviceDto> DevicesList(McpServer _server)
        {
            var query = QueryByApiKey(_server);
            var cf = from c in query select new MCPDeviceDto(c.Name, c.Id, c.DeviceType);
            var data = cf.ToList();
            return data;
        }

        /// <summary>
        /// 分页读取当前 MCP API key 可见的设备，并返回稳定设备 ID。
        /// </summary>
        /// <param name="offset">页索引，从 0 开始。</param>
        /// <param name="limit">每页条数，范围为 1 到 100。</param>
        /// <param name="_server">MCP 服务上下文。</param>
        /// <returns>当前授权范围内的一页设备。</returns>
        [McpServerTool(Name = "DevicesListPaged"), Description("Get a page of devices with stable IDs.")]
        public List<MCPDeviceDto> DevicesListPaged(int offset, int limit, McpServer _server)
        {
            offset = Math.Max(offset, 0);
            limit = Math.Clamp(limit < 1 ? 10 : limit, 1, 100);
            return QueryByApiKey(_server)
                .OrderBy(device => device.Id)
                .Skip(offset * limit)
                .Take(limit)
                .Select(device => new MCPDeviceDto(device.Name, device.Id, device.DeviceType))
                .ToList();
        }

        private IQueryable<Device> QueryByApiKey(McpServer _server)
        {
            var apiKey = _server.ServerOptions.Capabilities?.Experimental is { } experimental
                && experimental.TryGetValue("API_KEY", out var value)
                ? value?.ToString()
                : null;
            return QueryByApiKey(apiKey);
        }

        /// <summary>
        /// 根据 MCP API key 构造经过租户或客户范围限制的设备查询。
        /// </summary>
        /// <param name="apiKey">MCP API key。</param>
        /// <returns>仅包含启用设备且属于 key 所属范围的查询。</returns>
        /// <exception cref="UnauthorizedAccessException">API key 无效、禁用或找不到所属租户/客户时抛出。</exception>
        internal IQueryable<Device> QueryByApiKey(string apiKey)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new UnauthorizedAccessException("API_KEY is not valid");
            }

            var settings = _context.AISettings.AsNoTracking()
                .Where(a => a.MCP_API_KEY == apiKey)
                .Take(2)
                .ToList();
            if (settings.Count != 1 || !settings[0].Enable)
            {
                throw new UnauthorizedAccessException("API_KEY is not valid");
            }

            var ais = settings[0];

            if (ais.Role == UserRole.CustomerAdmin)
            {
                var customerId = _context.Customer.AsNoTracking()
                    .Where(c => !c.Deleted && c.AISettings != null && c.AISettings.Id == ais.Id)
                    .Select(c => (Guid?)c.Id)
                    .SingleOrDefault();
                if (!customerId.HasValue)
                {
                    throw new UnauthorizedAccessException("API_KEY owner is not valid");
                }

                return _context.Device.AsNoTracking()
                    .Where(c => !c.Deleted && c.CustomerId == customerId.Value);
            }

            if (ais.Role == UserRole.TenantAdmin)
            {
                var tenantId = _context.Tenant.AsNoTracking()
                    .Where(t => !t.Deleted && t.AISettings != null && t.AISettings.Id == ais.Id)
                    .Select(t => (Guid?)t.Id)
                    .SingleOrDefault();
                if (!tenantId.HasValue)
                {
                    throw new UnauthorizedAccessException("API_KEY owner is not valid");
                }

                return _context.Device.AsNoTracking()
                    .Where(c => !c.Deleted && c.TenantId == tenantId.Value);
            }

            throw new ArgumentException($"The role {ais.Role} is not valid");
        }

        /// <summary>
        /// Get the current connection status of the sub-device.
        /// </summary>
        /// <param name="_server"></param>
        /// <param name="deviceName"></param>
        /// <returns></returns>
        [McpServerTool, Description("Get the current connection status of the  device.")]
        public bool? GetDeviceStatus([Description("name of device")] string deviceName, McpServer _server)
        {
            var query = QueryByApiKey(_server);
            var deviceId = ResolveUniqueDeviceId(query, deviceName);
            return deviceId.HasValue ? ReadDeviceStatus(deviceId.Value) : null;
        }

        /// <summary>
        /// 按稳定设备 ID 读取当前连接状态，跨范围或软删除设备返回空值。
        /// </summary>
        /// <param name="deviceId">设备 ID。</param>
        /// <param name="_server">MCP 服务上下文。</param>
        /// <returns>设备状态，没有可见设备或状态属性时返回空值。</returns>
        [McpServerTool, Description("Get the current connection status of a device by stable ID.")]
        public bool? GetDeviceStatusById(Guid deviceId, McpServer _server)
        {
            var device = QueryByApiKey(_server).FirstOrDefault(c => c.Id == deviceId);
            return device is null ? null : ReadDeviceStatus(device.Id);
        }

        /// <summary>
        /// Get the current value of a variable of a sub-device.
        /// </summary>
        /// <param name="deviceName"></param>
        /// <param name="_server"></param>
        /// <returns></returns>
        [McpServerTool, Description("Get  device attributes.")]
        public Dictionary<string, object> GetDeviceAttributes(
            [Description("name of device")] string deviceName
            , McpServer _server)
        {
            var query = QueryByApiKey(_server);
            var deviceId = ResolveUniqueDeviceId(query, deviceName);
            return deviceId.HasValue ? ReadDeviceAttributes(deviceId.Value) : new Dictionary<string, object>();
        }

        /// <summary>
        /// 按稳定设备 ID读取当前属性快照，跨范围或软删除设备返回空字典。
        /// </summary>
        /// <param name="deviceId">设备 ID。</param>
        /// <param name="_server">MCP 服务上下文。</param>
        /// <returns>设备当前属性快照。</returns>
        [McpServerTool, Description("Get device attributes by stable ID.")]
        public Dictionary<string, object> GetDeviceAttributesById(Guid deviceId, McpServer _server)
        {
            var device = QueryByApiKey(_server).FirstOrDefault(c => c.Id == deviceId);
            return device is null ? new Dictionary<string, object>() : ReadDeviceAttributes(device.Id);
        }

        /// <summary>
        /// Get the current value of a variable of a sub-device.
        /// </summary>
        /// <param name="deviceName">设备名称</param>
        /// <param name="attributeName">属性名称</param>
        /// <param name="_server">MCP名称</param>
        /// <returns></returns>
        [McpServerTool, Description("Get the current value of a Attribute of a device.")]
        public object GetDeviceAttribute(
            [Description("name of device")] string deviceName,
            [Description("name of attribute")] string attributeName, McpServer _server)
        {
            var query = QueryByApiKey(_server);
            var deviceId = ResolveUniqueDeviceId(query, deviceName);
            return deviceId.HasValue ? ReadDeviceAttribute(deviceId.Value, attributeName) : null;
        }

        /// <summary>
        /// 按稳定设备 ID读取单个属性，跨范围或软删除设备返回空值。
        /// </summary>
        /// <param name="deviceId">设备 ID。</param>
        /// <param name="attributeName">属性名称。</param>
        /// <param name="_server">MCP 服务上下文。</param>
        /// <returns>属性值，没有可见设备或属性时返回空值。</returns>
        [McpServerTool, Description("Get a device attribute by stable ID.")]
        public object GetDeviceAttributeById(Guid deviceId, string attributeName, McpServer _server)
        {
            var device = QueryByApiKey(_server).FirstOrDefault(c => c.Id == deviceId);
            return device is null ? null : ReadDeviceAttribute(device.Id, attributeName);
        }

        private bool? ReadDeviceStatus(Guid deviceId)
            => _context.AttributeLatest.AsNoTracking()
                .Where(a => a.DeviceId == deviceId && a.KeyName == Constants._Active)
                .Select(a => a.Value_Boolean)
                .FirstOrDefault();

        private Dictionary<string, object> ReadDeviceAttributes(Guid deviceId)
            => _context.AttributeLatest.AsNoTracking()
                .Where(a => a.DeviceId == deviceId)
                .ToList()
                .Where(a => AttributeExposurePolicy.CanExposeValue(a.KeyName, includeSensitiveValues: false))
                .ToDictionary(x => x.KeyName, x => x.ToObject());

        private object ReadDeviceAttribute(Guid deviceId, string attributeName)
        {
            var attribute = _context.AttributeLatest.AsNoTracking()
                .FirstOrDefault(a => a.DeviceId == deviceId && a.KeyName == attributeName);
            if (attribute is not null
                && !AttributeExposurePolicy.CanExposeValue(attribute.KeyName, includeSensitiveValues: false))
            {
                return null;
            }

            return attribute?.ToObject();
        }

        private static Guid? ResolveUniqueDeviceId(IQueryable<Device> query, string deviceName)
        {
            var ids = query.Where(c => c.Name == deviceName)
                .Select(c => c.Id)
                .Take(2)
                .ToList();
            return ids.Count == 1 ? ids[0] : null;
        }
    }
}
