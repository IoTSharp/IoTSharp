#nullable enable

using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Transport.Mqtt;

/// <summary>本地 SQLite 和真实 TCP Broker。用可观察的回包验证隔离，不依赖等待一段时间后未收到消息。</summary>
public sealed class MqttBrokerAuthorizationTests
{
    [Fact(Timeout = 90000)]
    public async Task DeviceSessions_IsolateDeliveryCommandsAndRevocation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        await using var app = new AppFixture();
        var directory = app.CreateDataDirectory();
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var connection = $"Data Source={Path.Combine(directory, "IoTSharp.db")}";
        await app.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "mqtt-authorization-sqlite",
            DataBase = DataBaseType.Sqlite, TelemetryStorage = TelemetryStorage.SingleTable,
            MainConnectionString = connection, TelemetryConnectionString = connection,
            BlobStorageConnectionString = $"disk://path={Path.Combine(directory, "BlobStorage")}",
            MqttBrokerPort = port, CoapPort = 0,
            MqttTls = new MqttBrokerSetting { BindAddress = IPAddress.Loopback.ToString(), EnableTls = false },
            CertificateStateDirectory = Path.Combine(directory, "certificates")
        });
        using var admin = app.CreateClient();
        var own = (await app.CreateDeviceAsync(admin, "meter-A")).Data!;
        var ownToken = await app.GetDeviceAccessTokenAsync(admin, own.Id);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = new Tenant { Name = "tenant-B" };
        var customer = new Customer { Name = "other", Tenant = tenant };
        var other = new Device { Name = "meter-B", Tenant = tenant, Customer = customer };
        db.Device.Add(other);
        db.AfterCreateDevice(other);
        await db.SaveChangesAsync(ct);
        var otherToken = other.DeviceIdentity.IdentityId;

        using var a = new MqttClientFactory().CreateMqttClient();
        using var b = new MqttClientFactory().CreateMqttClient();
        var inboxA = Inbox(a);
        var inboxB = Inbox(b);
        Assert.Equal(MqttClientConnectResultCode.Success, (await a.ConnectAsync(Options("a", ownToken), ct)).ResultCode);
        Assert.Equal(MqttClientConnectResultCode.Success, (await b.ConnectAsync(Options("b", otherToken), ct)).ResultCode);
        using var rejected = new MqttClientFactory().CreateMqttClient();
        Assert.NotEqual(MqttClientConnectResultCode.Success,
            (await rejected.ConnectAsync(Options("a", otherToken, clean: false), ct)).ResultCode);
        Assert.NotEqual(MqttClientConnectResultCode.Success,
            (await rejected.ConnectAsync(Options("built-in", "unrecognized"), ct)).ResultCode);

        Assert.False(await Subscribe(a, "#"));
        Assert.False(await Subscribe(a, "devices/+/rpc/request/+/+"));
        Assert.False(await Subscribe(a, $"devices/{other.Id}/rpc/request/+/+"));
        Assert.False(await Subscribe(a, "$share/group/devices/me/attributes/response/+"));
        Assert.False(await Send(a, $"devices/{other.Id}/telemetry", "{}"));
        Assert.False(await Send(a, "gateway/connect", """{"device":"unexpected"}"""));
        Assert.False(await Send(a, $"devices/{other.Id}/rpc/request/Method/id", "{}"));
        Assert.False(await Send(a, $"devices/{own.Id}/rpc/request/Method/id", "{}"));
        Assert.False(await Send(a, "devices/me/attributes/request/R", "[]", $"devices/{other.Id}/rpc/request/Method/id"));
        Assert.False(await Send(a, "devices/me/telemetry", "{}", retain: true));
        Assert.True(await Send(a, "devices/me/telemetry", """{"temperature":23}"""));

        const string filter = "devices/me/attributes/response/+";
        Assert.True(await Subscribe(a, filter));
        Assert.True(await Subscribe(b, filter));
        Assert.True(await Send(a, "devices/me/attributes/request/R", """["CreateDateTime"]"""));
        var replyA = await inboxA.ReadAsync(ct);
        Assert.Equal("devices/me/attributes/response/R", replyA.Topic);
        Assert.Contains("CreateDateTime", replyA.ConvertPayloadToString());
        Assert.True(await Send(b, "devices/me/attributes/request/Other", "[]"));
        Assert.Equal("devices/me/attributes/response/Other", (await inboxB.ReadAsync(ct)).Topic);

        Assert.True(await Subscribe(a, $"devices/{own.Id}/rpc/request/+/+"));
        using var anonymous = app.CreateClient();
        using var denied = await anonymous.PostAsJsonAsync($"/api/Devices/{ownToken}/Rpc/Probe?timeout=2", new { }, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var clients = await admin.GetStringAsync("/api/Devices/ClientStatus", ct);
        Assert.Contains(own.Id.ToString(), clients);
        Assert.DoesNotContain(ownToken, clients);

        var command = admin.PostAsJsonAsync($"/api/Devices/{own.Id}/commands/Probe?timeout=10", new { value = 5 }, ct);
        var request = await inboxA.ReadAsync(ct);
        Assert.StartsWith($"devices/{own.Id}/rpc/request/Probe/", request.Topic);
        var responseTopic = request.Topic.Replace("/request/", "/response/", StringComparison.Ordinal);
        Assert.False(await Send(b, responseTopic, "foreign"));
        Assert.True(await Send(a, responseTopic, "confirmed"));
        using var response = await command.WaitAsync(ct);
        Assert.Equal("confirmed", await response.Content.ReadAsStringAsync(ct));
        Assert.False(await Send(a, responseTopic, "duplicate"));

        await a.UnsubscribeAsync(filter, ct);
        Assert.True(await Send(a, "devices/me/attributes/request/removed", "[]"));
        Assert.True(await Subscribe(a, filter));
        Assert.True(await Send(a, "devices/me/attributes/request/resumed", "[]", "devices/me/attributes/response/resumed"));
        Assert.Equal("devices/me/attributes/response/resumed", (await inboxA.ReadAsync(ct)).Topic);

        other.DeviceIdentity.IdentityId = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(ct);
        Assert.False(await Send(b, "devices/me/attributes", """{"reading":3}"""));
        Assert.False(await Subscribe(b, filter));
        Assert.NotEqual(MqttClientConnectResultCode.Success,
            (await rejected.ConnectAsync(Options("reconnect", otherToken), ct)).ResultCode);
        await a.DisconnectAsync(cancellationToken: ct);
        await b.DisconnectAsync(cancellationToken: ct);

        MqttClientOptions Options(string id, string token, bool clean = true) => new MqttClientOptionsBuilder()
            .WithClientId(id).WithProtocolVersion(MqttProtocolVersion.V500).WithCredentials(token)
            .WithTcpServer("127.0.0.1", port).WithCleanSession(clean).Build();

        async Task<bool> Subscribe(IMqttClient client, string topic)
        {
            var result = await client.SubscribeAsync(topic, MqttQualityOfServiceLevel.AtLeastOnce, ct);
            return (int)Assert.Single(result.Items).ResultCode < 128;
        }

        async Task<bool> Send(IMqttClient client, string topic, string body, string? response = null, bool retain = false)
        {
            var builder = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(body)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).WithRetainFlag(retain);
            if (response != null)
                builder.WithResponseTopic(response);
            return (await client.PublishAsync(builder.Build(), ct)).IsSuccess;
        }
    }

    private static ChannelReader<MqttApplicationMessage> Inbox(IMqttClient client)
    {
        var messages = Channel.CreateBounded<MqttApplicationMessage>(12);
        client.ApplicationMessageReceivedAsync += args =>
        {
            Assert.True(messages.Writer.TryWrite(args.ApplicationMessage));
            return Task.CompletedTask;
        };
        return messages.Reader;
    }
}
