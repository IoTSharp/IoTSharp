using IoTSharp.EventBus;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.AspNetCore.Routing;
using System;
using System.Threading.Tasks;

namespace IoTSharp.Services.MQTTControllers
{
    [MqttController]
    [MqttRoute("devices/{devname}/alarm")]
    [MqttRoute("devices/{devname}/Alarm")]
    public class AlarmController : MqttBaseController
    {
        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly IPublisher _queue;

        private string _devname;
        private Device device;

        public AlarmController(ILogger<TelemetryController> logger, IServiceScopeFactory scopeFactor, IPublisher queue)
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
            }
        }

        [MqttRoute()]
        public async Task UpdateStatus()
        {
            var dto = JsonObjectSerializer.Deserialize<CreateAlarmDto>(Message.ConvertPayloadToString());
            dto.SourceTenantId = device.TenantId.GetValueOrDefault();
            dto.SourceCustomerId = device.CustomerId.GetValueOrDefault();
            dto.OriginatorName = device.Id.ToString("D");
            dto.OriginatorType = device.DeviceType == DeviceType.Gateway ? OriginatorType.Gateway : OriginatorType.Device;
            await _queue.PublishDeviceAlarm(dto);
            await Ok();
        }
    }
}
