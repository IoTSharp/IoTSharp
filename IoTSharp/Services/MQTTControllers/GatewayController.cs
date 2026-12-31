using IoTSharp.EventBus;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Extensions;
using IoTSharp.Gateways;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.AspNetCore.Routing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Collections;
using System.Buffers;

namespace IoTSharp.Services.MQTTControllers
{
    /// <summary>
    /// 兼容thingsboard协议
    /// </summary>
    [MqttController]
    [MqttRoute("v1/gateway")]
    public class V1GatewayController : GatewayController
    {
        public V1GatewayController(ILogger<GatewayController> logger, IServiceScopeFactory scopeFactor,
         IOptions<AppSettings> options, IPublisher queue
         ) : base(logger, scopeFactor, options, queue)
        {
        }
    }

    [MqttController]
    [MqttRoute("gateway")]
    [MqttRoute("Gateway")]
    public class GatewayController : MqttBaseController
    {
        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly IPublisher _queue;
        public GatewayController(ILogger<GatewayController> logger, IServiceScopeFactory scopeFactor,
            IOptions<AppSettings> options, IPublisher queue
            )
        {
            _logger = logger;
            _scopeFactor = scopeFactor;
            _queue = queue;
        }

        [MqttRoute("telemetry")]
        public Task telemetry() => PublishReportsAsync(DataCatalog.TelemetryData);

        [MqttRoute("attributes")]
        public Task Attributes() => PublishReportsAsync(DataCatalog.AttributeData);

        /// <summary>按子设备和原始上报顺序入队。失败时终止后缀，已入队的前缀不自动重发。</summary>
        private async Task PublishReportsAsync(DataCatalog catalog)
        {
            try
            {
                var gateway = GetSessionItem<Device>();
                var reports = JsonObjectSerializer.Deserialize<Dictionary<string, List<GatewayPlayload>>>(Message.ConvertPayloadToString())
                    ?? throw new FormatException("网关上报为空。");
                ValidateReports(reports);
                var targets = await gateway.ResolveGatewayReportTargetsAsync(reports.Keys, _scopeFactor);
                await _queue.PublishActive(gateway.Id, ActivityStatus.Activity);
                foreach (var (name, items) in reports)
                {
                    var childId = targets[name];
                    await _queue.PublishActive(childId, ActivityStatus.Activity);
                    foreach (var item in items)
                    {
                        var data = new PlayloadData
                        {
                            DeviceId = childId,
                            ts = new DateTime(item.Ticks, DateTimeKind.Utc),
                            MsgBody = item.Values,
                            DataSide = DataSide.ClientSide,
                            DataCatalog = catalog
                        };
                        if (catalog == DataCatalog.AttributeData)
                            await _queue.PublishAttributeData(data);
                        else
                            await _queue.PublishTelemetryData(data);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("网关 {Catalog} 上报未确认，异常类型 {ErrorType}", catalog, ex.GetType().Name);
                await BadMessage();
                return;
            }
            await Ok();
        }

        /// <summary>先验证整包的名称、测点和 .NET ticks，防止报文尾部格式错误时已创建设备或发布前缀。</summary>
        private static void ValidateReports(Dictionary<string, List<GatewayPlayload>> reports)
        {
            if (reports.Count == 0)
                throw new FormatException("网关上报缺少设备。");
            foreach (var (name, items) in reports)
            {
                if (string.IsNullOrWhiteSpace(name) || items is not { Count: > 0 })
                    throw new FormatException("网关上报缺少设备名称或数据项。");
                foreach (var item in items)
                {
                    if (item?.Values is not { Count: > 0 }
                        || item.Ticks < DateTime.MinValue.Ticks || item.Ticks > DateTime.MaxValue.Ticks
                        || item.Values.Keys.Any(string.IsNullOrWhiteSpace))
                        throw new FormatException("网关上报的采集时间或测点无效。");
                }
            }
        }

        [MqttRoute("{devname}/connect")]
        public async Task on_connect_bydevname(string devname)
        {
            var _dev = GetSessionItem<Device>();
            await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);

            var device = _dev.JudgeOrCreateNewDevice(devname, _scopeFactor, _logger);
            if (device != null)
            {
                await _queue.PublishConnect(device.Id, ConnectStatus.Connected);
            }
            else
            {
                _logger.LogWarning("未能创建或者找到网关的设备。");
            }
            await Ok();
        }
        [MqttRoute("{devname}/disconnect")]
        public async Task on_disconnect_bydevname(string devname)
        {
            var _dev = GetSessionItem<Device>();
            await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
            var device = _dev.JudgeOrCreateNewDevice(devname, _scopeFactor, _logger);
            if (device != null)
            {
                await _queue.PublishConnect(device.Id, ConnectStatus.Disconnected);
            }
            else
            {
                _logger.LogWarning("未能创建或者找到网关的设备。");
            }
            await Ok();
        }
        [MqttRoute("connect")]
        public async Task on_connect()
        {
            var _dev = GetSessionItem<Device>();
            var ds = JsonObjectSerializer.Deserialize<GatewayDeviceStatus>(Message.ConvertPayloadToString());
            await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
            if (ds != null)
            {
                var device = _dev.JudgeOrCreateNewDevice(ds.Device, _scopeFactor, _logger);
                if (device != null)
                {
                    await _queue.PublishConnect(device.Id, ConnectStatus.Connected);
                }
                else
                {
                    _logger.LogWarning("未能创建或者找到网关的设备。");
                }
            }
            else
            {
                _logger.LogWarning("无法获取网关的子设备。");
            }
            await Ok();
        }

        [MqttRoute("disconnect")]
        public async Task Disconnect()
        {
            var _dev = GetSessionItem<Device>();
            var ds = JsonObjectSerializer.Deserialize<GatewayDeviceStatus>(Message.ConvertPayloadToString());
            await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
            if (ds != null)
            {
                var device = _dev.JudgeOrCreateNewDevice(ds.Device, _scopeFactor, _logger);
                if (device != null)
                {
                    await _queue.PublishConnect(device.Id, ConnectStatus.Disconnected);
                }
                else
                {
                    _logger.LogWarning("未能创建或者找到网关的设备。");
                }
            }
            else
            {
                _logger.LogWarning("无法获取网关的子设备。");
            }
            await Ok();
        }

        [MqttRoute("xml")]
        public async Task UploadXmlData()
        {
            try
            {
                var _dev = GetSessionItem<Device>();
                await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
                await using var scope = _scopeFactor.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<RawDataGateway>()
                    .ExecuteAsync(_dev, "xml", Message.ConvertPayloadToString());
                _logger.LogInformation("XML 网关处理完成，代码 {Code}，消息长度 {MessageLength}", result.Code, result.Msg?.Length ?? 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "XML 网关处理失败，异常类型 {ExceptionType}", ex.GetType().Name);
            }
            await Ok();
        }

        [MqttRoute("json")]
        public async Task UploadJsonData()
        {
            try
            {
                var _dev = GetSessionItem<Device>();
                await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
                await using var scope = _scopeFactor.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<RawDataGateway>()
                    .ExecuteAsync(_dev, "json", Message.ConvertPayloadToString());
                _logger.LogInformation("JSON 网关处理完成，代码 {Code}，消息长度 {MessageLength}", result.Code, result.Msg?.Length ?? 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "JSON 网关处理失败，异常类型 {ExceptionType}", ex.GetType().Name);
            }
            await Ok();
        }

        [MqttRoute("kepserverex")]
        public async Task KepServerEx()
        {
            try
            {
                var _dev = GetSessionItem<Device>();
                if (_dev != null)
                {
                    await _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
                    await using var scope = _scopeFactor.CreateAsyncScope();
                    var result = await scope.ServiceProvider.GetRequiredService<KepServerEx>()
                        .ExecuteAsync(_dev, Message.Payload.ToArray());
                    _logger.LogInformation("KepServerEx 网关处理完成，代码 {Code}，消息长度 {MessageLength}", result.Code, result.Msg?.Length ?? 0);
                    await Ok();
                }
                else
                {
                    await BadMessage();
                    _logger.LogWarning("KepServerEx 网关处理时未找到设备");
                }

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "KepServerEx 网关处理失败，异常类型 {ExceptionType}", ex.GetType().Name);
            }

        }
    }
}
