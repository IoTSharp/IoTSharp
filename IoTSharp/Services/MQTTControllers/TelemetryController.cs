using IoTSharp.EventBus;
using EasyCaching.Core;
using IoTSharp.Data;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.AspNetCore.Routing;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using System.Buffers;

namespace IoTSharp.Services.MQTTControllers
{
    [MqttController]
    [MqttRoute("devices/{devname}/telemetry")]
    [MqttRoute("devices/{devname}/Telemetry")]
    public class TelemetryController : MqttBaseController
    {
        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly IPublisher _queue;
        private string _devname;
        private Device device;

        public TelemetryController(ILogger<TelemetryController> logger, IServiceScopeFactory scopeFactor, IPublisher queue)
        {

            _logger = logger;
            _scopeFactor = scopeFactor;
            _queue = queue;

        }

        public string devname
        {
            get
            {
                return _devname;
            }
            set
            {
                _devname = value;
                var _dev = GetSessionItem<Device>();
                device = _dev.JudgeOrCreateNewDevice(devname, _scopeFactor, _logger);
                _queue.PublishActive(_dev.Id, ActivityStatus.Activity);
                if (_dev.DeviceType == DeviceType.Gateway)
                {
                    _queue.PublishActive(device.Id, ActivityStatus.Activity);
                }
            }
        }

        [MqttRoute("xml/{keyname}")]
        public Task telemetry_xml(string keyname) => PublishAsync(() =>
        {
            var xml = new System.Xml.XmlDocument();
            xml.LoadXml(Message.ConvertPayloadToString());
            return new Dictionary<string, object> { [keyname] = xml };
        });

        [MqttRoute("binary/{keyname}")]
        public Task telemetry_binary(string keyname) => PublishAsync(() =>
            new Dictionary<string, object> { [keyname] = Message.Payload.ToArray() });

        [MqttRoute()]
        public Task telemetry() => Message.Payload.Length == 0
            ? Ok()
            : PublishAsync(() => Message.ConvertPayloadToDictionary());

        /// <summary>等待消息总线接收后再允许路由转发。失败时不记录原始报文。</summary>
        private async Task PublishAsync(Func<Dictionary<string, object>> decode)
        {
            try
            {
                await _queue.PublishTelemetryData(new PlayloadData
                {
                    DeviceId = device.Id,
                    MsgBody = decode() ?? throw new FormatException("设备遥测上报为空。"),
                    DataSide = DataSide.ClientSide,
                    DataCatalog = DataCatalog.TelemetryData
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning("设备遥测上报未确认，异常类型 {ErrorType}", ex.GetType().Name);
                await BadMessage();
                return;
            }
            await Ok();
        }
    }
}
