#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus;
using IoTSharp.Test.Devices;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.AspNetCore.Routing.Testing;
using Xunit;

namespace IoTSharp.Test.Transport.Mqtt;

/// <summary>在实际 MQTT 路由中验证设备和网关上报的入队确认。</summary>
public sealed class MqttUploadTests
{
    /// <summary>发布尚未结束时阻止路由返回，失败时禁止转发原始报文及继续发布网关后缀。</summary>
    [Theory]
    [InlineData("devices/me/telemetry", DataCatalog.TelemetryData, true)]
    [InlineData("devices/me/telemetry", DataCatalog.TelemetryData, false)]
    [InlineData("gateway/telemetry", DataCatalog.TelemetryData, true)]
    [InlineData("gateway/telemetry", DataCatalog.TelemetryData, false)]
    [InlineData("gateway/attributes", DataCatalog.AttributeData, true)]
    [InlineData("gateway/attributes", DataCatalog.AttributeData, false)]
    public async Task Upload_WaitsForQueueAndRejectsFailedPublish(string topic, DataCatalog catalog, bool accepted)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new ControlledPublisher();
        using var host = MqttRoutingTestHost.Create(services =>
        {
            ControlledPublisher.AddDeviceDatabase(services);
            services.AddSingleton<IPublisher>(queue);
            services.AddIoTSharpMqttServer(new MqttBrokerSetting());
        });
        var device = new Device { Id = Guid.NewGuid(), Name = "meter-A", DeviceType = DeviceType.Device };
        var gateway = topic.StartsWith("gateway/", StringComparison.Ordinal);
        var first = new DateTime(2026, 12, 14, 1, 20, 0, DateTimeKind.Utc);
        var second = first.AddSeconds(-1);
        var payload = gateway
            ? $$$"""
                {"meter-A":[{"ts":{{{first.Ticks}}},"values":{"Reading":"A-1"}},{"ts":{{{second.Ticks}}},"values":{"Reading":"B-2"}}]}
                """
            : """{"Reading":"A-1"}""";
        var invocation = host.InvokeControllerAsync(MqttTestMessages.Create(topic, payload),
            sessionItems: new Dictionary<string, object> { [nameof(Device)] = device },
            cancellationToken: timeout.Token);

        await Task.WhenAny(queue.Started.Task, invocation).WaitAsync(timeout.Token);
        if (invocation.IsCompleted)
            await invocation;
        Assert.False(invocation.IsCompleted);
        Assert.Single(queue.Reports);
        if (accepted)
            queue.Confirmation.SetResult();
        else
            queue.Confirmation.SetException(new TimeoutException());

        var result = await invocation.WaitAsync(timeout.Token);
        Assert.True(result.IsMatched);
        Assert.Equal(accepted, result.InterceptingPublishContext.ProcessPublish);
        Assert.Equal(gateway && accepted ? 2 : 1, queue.Reports.Count);
        AssertReport(0, "A-1", first);
        if (gateway && accepted)
            AssertReport(1, "B-2", second);

        void AssertReport(int index, string reading, DateTime timestamp)
        {
            var (route, message) = queue.Reports[index];
            Assert.Equal(catalog, route);
            Assert.Equal(catalog, message.DataCatalog);
            Assert.Equal(device.Id, message.DeviceId);
            Assert.Equal(DataSide.ClientSide, message.DataSide);
            Assert.Equal(reading, message.MsgBody["Reading"].ToString());
            if (gateway)
            {
                Assert.Equal(timestamp, message.ts);
                Assert.Equal(DateTimeKind.Utc, message.ts.Kind);
            }
        }
    }
}
