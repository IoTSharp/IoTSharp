#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus;
using IoTSharp.Test.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet.AspNetCore.Routing.Testing;
using Xunit;

namespace IoTSharp.Test.Transport.Mqtt;

/// <summary>在实际 MQTT 路由中验证设备和网关上报的入队确认。</summary>
public sealed class MqttUploadTests
{
    /// <summary>告警归属来自已认证的 MQTT 会话，忽略报文中的自报范围。</summary>
    [Fact]
    public async Task AlarmUsesSessionOwnership()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new ControlledPublisher();
        queue.Confirmation.SetResult();
        using var host = MqttRoutingTestHost.Create(services =>
        {
            ControlledPublisher.AddDeviceDatabase(services);
            services.AddSingleton<IPublisher>(queue);
            services.AddIoTSharpMqttServer(new MqttBrokerSetting());
        });
        var device = new Device { Name = "meter", TenantId = Guid.NewGuid(), CustomerId = Guid.NewGuid() };
        var payload = System.Text.Json.JsonSerializer.Serialize(new CreateAlarmDto
        {
            AlarmType = "temperature", SourceTenantId = Guid.NewGuid(), SourceCustomerId = Guid.NewGuid()
        });
        await host.InvokeControllerAsync(MqttTestMessages.Create("devices/me/alarm", payload),
            sessionItems: new Dictionary<string, object> { [nameof(Device)] = device }, cancellationToken: timeout.Token);
        var alarm = Assert.Single(queue.Alarms);
        Assert.Equal(device.Id.ToString("D"), alarm.OriginatorName);
        Assert.Equal(device.TenantId, alarm.SourceTenantId);
        Assert.Equal(device.CustomerId, alarm.SourceCustomerId);
    }

    /// <summary>后缀无效时整包拒绝，网关不能提前报告活动或将正常前缀发布给消费者。</summary>
    [Theory]
    [InlineData("gateway/telemetry", """{"a":[{"values":{"k":1}}],"b":[{"ts":-1,"values":{"k":2}}]}""")]
    [InlineData("gateway/attributes", """{"a":[{"values":{"k":1}},{"ts":3155378976000000000,"values":{"k":2}}]}""")]
    [InlineData("gateway/attributes", """{"a":[{"values":{"k":1}},{"values":null}]}""")]
    [InlineData("gateway/telemetry", """{"a":[{"values":{"k":1}}],"b":null}""")]
    [InlineData("gateway/telemetry", """{"a":[{"values":{"k":1}},null]}""")]
    [InlineData("gateway/telemetry", """{"a":[{"values":{"k":1}}]," ":[{"values":{"k":2}}]}""")]
    [InlineData("gateway/attributes", """{"a":[{"values":{"k":1}},{"values":{}}]}""")]
    [InlineData("devices/me/telemetry", "null")]
    [InlineData("devices/me/telemetry", "  ")]
    public async Task Upload_InvalidPayload_RejectsBeforePublishing(string topic, string payload)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var queue = new ControlledPublisher();
        queue.Confirmation.SetResult();
        using var host = MqttRoutingTestHost.Create(services =>
        {
            ControlledPublisher.AddDeviceDatabase(services);
            services.AddSingleton<IPublisher>(queue);
            services.AddIoTSharpMqttServer(new MqttBrokerSetting());
        });
        var result = await host.InvokeControllerAsync(MqttTestMessages.Create(topic, payload),
            sessionItems: new Dictionary<string, object> { [nameof(Device)] = new Device { Name = "meter-A" } },
            cancellationToken: timeout.Token);

        Assert.True(result.IsMatched);
        Assert.False(result.InterceptingPublishContext.ProcessPublish);
        Assert.Empty(queue.Reports);
        if (topic.StartsWith("gateway/", StringComparison.Ordinal))
            Assert.Empty(queue.Activities);
    }

    /// <summary>只复用当前网关名下、区分大小写的已绑定设备，新增子设备沿用原凭据和默认属性流程。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GatewayTargets_OnlyUseOwnedChildrenAndRejectWrongTenant(bool invalidTenant)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var services = new ServiceCollection();
        ControlledPublisher.AddDeviceDatabase(services);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = new Tenant { Name = "tenant-A" };
        var customer = new Customer { Name = "customer-A", Tenant = tenant };
        var child = new Device
        {
            Name = "Meter", Tenant = invalidTenant ? new Tenant { Name = "tenant-B" } : tenant, Customer = customer
        };
        var gateway = new Gateway
        {
            Name = "gateway", DeviceType = DeviceType.Gateway, Tenant = tenant, Customer = customer, Children = [child]
        };
        var other = new Gateway
        {
            Name = "other", DeviceType = DeviceType.Gateway, Tenant = tenant, Customer = customer,
            Children = [new Device { Name = "meter", Tenant = tenant, Customer = customer }]
        };
        context.Gateway.AddRange(gateway, other);
        await context.SaveChangesAsync(timeout.Token);
        context.ChangeTracker.Clear();
        var session = new Device { Id = gateway.Id, DeviceType = DeviceType.Gateway, TenantId = tenant.Id, CustomerId = customer.Id };
        var factory = provider.GetRequiredService<IServiceScopeFactory>();
        var names = new[] { "meter", "me", "Meter" };
        if (invalidTenant)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.ResolveGatewayReportTargetsAsync(names, factory).WaitAsync(timeout.Token));
            Assert.Equal(4, await context.Device.CountAsync(timeout.Token));
            return;
        }

        var ids = await session.ResolveGatewayReportTargetsAsync(names, factory).WaitAsync(timeout.Token);
        Assert.Equal(gateway.Id, ids["me"]);
        Assert.Equal(child.Id, ids["Meter"]);
        Assert.NotEqual(other.Children[0].Id, ids["meter"]);
        var created = await context.Device.Include(d => d.Owner)
            .SingleAsync(d => d.Id == ids["meter"], timeout.Token);
        Assert.Equal(gateway.Id, created.Owner.Id);
        Assert.Equal(tenant.Id, created.TenantId);
        Assert.Equal(customer.Id, created.CustomerId);
        Assert.True(await context.DeviceIdentities.AnyAsync(i => i.DeviceId == created.Id, timeout.Token));
        Assert.True(await context.AttributeLatest.AnyAsync(x => x.DeviceId == created.Id && x.KeyName == "CreateDateTime", timeout.Token));
        var repeated = await session.ResolveGatewayReportTargetsAsync(names, factory).WaitAsync(timeout.Token);
        Assert.Equal(created.Id, repeated["meter"]);
        Assert.Equal(5, await context.Device.CountAsync(timeout.Token));
    }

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
        var gateway = topic.StartsWith("gateway/", StringComparison.Ordinal);
        var tenant = new Tenant { Name = "tenant" };
        var customer = new Customer { Name = "customer", Tenant = tenant };
        var device = new Device { Name = "meter-A", Tenant = tenant, Customer = customer };
        var sender = gateway ? new Gateway
        {
            Name = "gateway", Tenant = tenant, Customer = customer, DeviceType = DeviceType.Gateway, Children = [device]
        } : device;
        using var host = MqttRoutingTestHost.Create(services =>
        {
            ControlledPublisher.AddDeviceDatabase(services);
            services.AddSingleton<IPublisher>(queue);
            services.AddIoTSharpMqttServer(new MqttBrokerSetting());
        });
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Device.Add(sender);
        await db.SaveChangesAsync(timeout.Token);
        var first = new DateTime(2026, 12, 14, 1, 20, 0, DateTimeKind.Utc);
        var second = first.AddSeconds(-1);
        var payload = gateway
            ? $$$"""
                {"meter-A":[{"ts":{{{first.Ticks}}},"values":{"Reading":"A-1"}},{"ts":{{{second.Ticks}}},"values":{"Reading":"B-2"}}]}
                """
            : """{"Reading":"A-1"}""";
        var invocation = host.InvokeControllerAsync(MqttTestMessages.Create(topic, payload),
            sessionItems: new Dictionary<string, object> { [nameof(Device)] = sender },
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
