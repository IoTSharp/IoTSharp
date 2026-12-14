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
        private readonly IServiceScope _scope;
        private readonly RawDataGateway _rawData;
        private readonly KepServerEx _kep;
        public GatewayController(ILogger<GatewayController> logger, IServiceScopeFactory scopeFactor,
            IOptions<AppSettings> options, IPublisher queue
            )
        {
            _logger = logger;
            _scopeFactor = scopeFactor;
            _queue = queue;
            _scope = scopeFactor.CreateScope();
            _rawData = _scope.ServiceProvider.GetService<RawDataGateway>();
            _kep = _scope.ServiceProvider.GetService<KepServerEx>();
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
                await _queue.PublishActive(gateway.Id, ActivityStatus.Activity);
                foreach (var (name, items) in reports)
                {
                    var child = gateway.JudgeOrCreateNewDevice(name, _scopeFactor, _logger)
                        ?? throw new InvalidOperationException("未找到上报的子设备。");
                    await _queue.PublishActive(child.Id, ActivityStatus.Activity);
                    foreach (var item in items)
                    {
                        var data = new PlayloadData
                        {
                            DeviceId = child.Id,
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
                var result = await _rawData.ExecuteAsync(_dev, "xml", Message.ConvertPayloadToString());
                _logger.LogInformation($"调用XML网关处理语句返回:{result.Code}-{result.Msg}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"调用XML网关失败:{ex.Message}");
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
                var result = await _rawData.ExecuteAsync(_dev, "json", Message.ConvertPayloadToString());
                _logger.LogInformation($"调用Json网关处理语句返回:{result.Code}-{result.Msg}");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"调用Json网关失败:{ex.Message}");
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
                    var result = await _kep.ExecuteAsync(_dev, Message.Payload.ToArray());
                    _logger.LogInformation($"调用KepServerEx网关处理语句返回:{result.Code}-{result.Msg}");
                    await Ok();
                }
                else
                {
                    await BadMessage();
                    _logger.LogWarning($"调用KepServerEx网关时未找到设备");
                }

            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"调用KepServerEx失败:{ex.Message}");
            }

        }
    }
}
