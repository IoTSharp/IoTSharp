#nullable enable

using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Services;
using IoTSharp.Test.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static IoTSharp.Services.MqttTopicAuthorization;

namespace IoTSharp.Test.Transport.Mqtt;

/// <summary>设备范围、协议方向及身份有效性的回归矩阵。</summary>
public sealed class MqttTopicAuthorizationTests
{
    [Theory]
    [InlineData("devices/me/telemetry")]
    [InlineData("devices/meter-A/Telemetry/xml/PressurePSI")]
    [InlineData("devices/me/attributes/binary/Blob")]
    [InlineData("devices/me/Attributes")]
    [InlineData("devices/me/Alarm")]
    [InlineData("devices/me/data/json")]
    [InlineData("devices/me/Data/binary")]
    [InlineData("devices/me/rpc/request/Probe")]
    [InlineData("devices/me/Rpc/request/Probe")]
    [InlineData("devices/me/attributes/request/Request-A")]
    [InlineData("devices/me/Attributes/request/Key/Request-A/xml")]
    [InlineData("devices/me/attributes/request/Key/Request-A/binary")]
    public void RegisteredDeviceRoutes_PreserveExactSpelling(string topic)
    {
        Assert.NotEqual(Operation.Deny, Classify(new Device { Name = "meter-A" }, topic, null!));
    }

    [Theory]
    [InlineData("devices/Meter-A/telemetry")]
    [InlineData("devices/me/TELEMETRY")]
    [InlineData("devices/me/rpc/request/Probe/Req")]
    [InlineData("devices/me/Rpc/request/Probe/Req")]
    [InlineData("devices/me/attributes/update")]
    [InlineData("devices/me/attributes/response/id")]
    [InlineData("devices/me/telemetry/xml/Key/extra")]
    [InlineData("devices/me/attributes//key")]
    [InlineData("devices/+/telemetry")]
    [InlineData("devices/me/unknown")]
    [InlineData("v1/gateway/attributes")]
    [InlineData("Gateway/telemetry")]
    [InlineData("$iotsharp/private")]
    public void ClientPublish_CannotExpandTheProtocol(string topic)
    {
        Assert.Equal(Operation.Deny, Classify(new Device { Name = "meter-A" }, topic, null!));
    }

    [Theory]
    [InlineData("#")]
    [InlineData("devices/#")]
    [InlineData("devices/+/rpc/request/+/+")]
    [InlineData("devices/me/#")]
    [InlineData("devices/me/rpc/#")]
    [InlineData("devices/me/rpc/request/+/#")]
    [InlineData("devices/me/rpc/response/+/+")]
    [InlineData("devices/me/attributes/request/+")]
    [InlineData("devices/me/attributes/response/partial+")]
    [InlineData("devices/me/telemetry")]
    [InlineData("devices//attributes/update/")]
    [InlineData("$share/g/devices/me/attributes/response/+")]
    [InlineData("$SYS/#")]
    public void Subscription_DeniesGlobalAndUplinkTopics(string filter)
    {
        Assert.False(CanSubscribe(new Device(), filter));
        Assert.False(CanSubscribe(new Gateway { DeviceType = DeviceType.Gateway }, filter));
    }

    [Fact]
    public void DeviceAndConnection_AreBothPartOfTheDeliveryAddress()
    {
        var a = new Device { TenantId = Guid.NewGuid(), CustomerId = Guid.NewGuid() };
        var b = new Device { TenantId = a.TenantId, CustomerId = a.CustomerId };
        var connection = Guid.NewGuid();
        const string reply = "devices/me/attributes/response/Request-A";
        Assert.True(CanSubscribe(a, $"devices/{a.Id}/rpc/request/+/+"));
        Assert.True(CanSubscribe(a, $"devices/{a.Id}/attributes/update/"));
        Assert.False(CanSubscribe(a, $"devices/{b.Id}/rpc/request/+/+"));
        Assert.NotEqual(ScopeTopic(a, connection, reply), ScopeTopic(b, connection, reply));
        Assert.NotEqual(ScopeTopic(a, connection, reply), ScopeTopic(a, Guid.NewGuid(), reply));
        Assert.Equal(Operation.Deny, Classify(a, "devices/me/attributes/request/Request-A", "devices/me/attributes/response/request-a"));
        Assert.Equal(Operation.AttributeRequest, Classify(a, "devices/me/attributes/request/Request-A", reply));
    }

    [Fact(Timeout = 20000)]
    public async Task OwnershipAndRole_MustBothAuthorizeTheOperation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var services = new ServiceCollection();
        ControlledPublisher.AddDeviceDatabase(services);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var a = new Tenant { Name = "a" };
        var b = new Tenant { Name = "b" };
        var customer = new Customer { Name = "c1", Tenant = a };
        var sister = new Customer { Name = "c2", Tenant = a };
        var foreign = new Customer { Name = "c3", Tenant = b };
        var own = new Device { Name = "own", Tenant = a, Customer = customer };
        var sibling = new Device { Name = "sibling", Tenant = a, Customer = sister };
        var other = new Device { Name = "other", Tenant = b, Customer = foreign };
        var mixed = new Device { Name = "mixed", Tenant = a, Customer = foreign };
        var deleted = new Device { Name = "deleted", Tenant = a, Customer = customer, Deleted = true };
        db.Device.AddRange(own, sibling, other, mixed, deleted);
        db.AfterCreateDevice(own);
        db.AfterCreateDevice(other);
        await db.SaveChangesAsync(token);
        var normal = Principal(UserRole.NormalUser, a.Id, customer.Id);
        var admin = Principal(UserRole.CustomerAdmin, a.Id, customer.Id);
        var tenant = Principal(UserRole.TenantAdmin, a.Id, customer.Id);
        Assert.Equal(own.Id, (await normal.Filter(db).SingleAsync(token)).Id);
        Assert.False(await normal.Filter(db, manage: true).AnyAsync(token));
        Assert.Equal(own.Id, (await admin.Filter(db, manage: true).SingleAsync(token)).Id);
        Assert.Equal(3, await Principal(UserRole.SystemAdmin, Guid.Empty, Guid.Empty).Filter(db, manage: true).CountAsync(token));
        var targets = await tenant.Filter(db, manage: true).Select(d => d.Id).ToListAsync(token);
        Assert.Equal(2, targets.Count);
        Assert.Contains(own.Id, targets);
        Assert.Contains(sibling.Id, targets);
        Assert.False(await Principal(UserRole.CustomerAdmin, a.Id, foreign.Id).Filter(db).AnyAsync(token));
        Assert.False(await Principal(UserRole.CustomerAdmin, a.Id, customer.Id, duplicate: true).Filter(db).AnyAsync(token));
        Assert.False(await Principal(UserRole.TenantAdmin, Guid.Empty, customer.Id).Filter(db).AnyAsync(token));

        var accessToken = own.DeviceIdentity.IdentityId;
        var accepted = await MqttDeviceSession.AuthenticateAsync(db, null!, accessToken, "", token);
        var session = new MqttDeviceSession(Assert.IsType<Device>(accepted));
        Assert.True(await session.IsCurrentAsync(db, token));
        other.DeviceIdentity.IdentityId = accessToken;
        await db.SaveChangesAsync(token);
        Assert.Null(await db.Device.ResolveAccessTokenAsync(accessToken, token));
        Assert.Null(await MqttDeviceSession.AuthenticateAsync(db, null!, accessToken, "", token));
        other.DeviceIdentity.IdentityId = "distinct";
        customer.Deleted = true;
        await db.SaveChangesAsync(token);
        Assert.False(await session.IsCurrentAsync(db, token));
        Assert.Null(await db.Device.ResolveAccessTokenAsync(accessToken, token));
        Assert.False(await admin.Filter(db).AnyAsync(token));
    }

    private static DeviceUserScope Principal(UserRole role, Guid tenant, Guid customer, bool duplicate = false)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Role, role.ToString()),
            new(IoTSharpClaimTypes.Tenant, tenant.ToString()),
            new(IoTSharpClaimTypes.Customer, customer.ToString())
        };
        if (duplicate)
            claims.Add(new Claim(IoTSharpClaimTypes.Customer, Guid.NewGuid().ToString()));
        return DeviceUserScope.From(new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
    }
}
