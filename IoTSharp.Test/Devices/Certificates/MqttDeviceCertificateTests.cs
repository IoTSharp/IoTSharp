#nullable enable

using IoTSharp.Contracts;
using IoTSharp.Controllers;
using IoTSharp.Data;
using IoTSharp.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Diagnostics.Logger;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Devices.Certificates;

/// <summary>通过真实 MQTT TLS 端口验证设备证书登录及吊销。</summary>
public sealed class MqttDeviceCertificateTests
{
    [Fact(Timeout = 75000)]
    public async Task EnableTlsByDomain_PersistsAcrossRestart_AndEnforcesCertificateRevocation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var token = timeout.Token;
        await using var app = new AppFixture();
        var directory = app.CreateDataDirectory();
        var ca = new MqttBrokerSetting
        {
            EnableTls = false,
            EnableSm2Certificates = false,
            BindAddress = IPAddress.Loopback.ToString(),
            DomainName = "mqtts://127.0.0.1",
            CACertificateFile = Path.Combine(directory, "ca.crt"),
            CAPrivateKeyFile = Path.Combine(directory, "ca.key"),
            CertificateFile = Path.Combine(directory, "broker.crt"),
            PrivateKeyFile = Path.Combine(directory, "broker.key"),
            Sm2CACertificateFile = Path.Combine(directory, "sm2.crt"),
            Sm2CAPrivateKeyFile = Path.Combine(directory, "sm2.key")
        };
        var certificateDirectory = Path.Combine(directory, "internal-tls");

        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            ca.TlsPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var connection = $"Data Source={Path.Combine(directory, "IoTSharp.db")}";
        await app.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "mqtt-certificate-sqlite",
            DataBase = DataBaseType.Sqlite,
            TelemetryStorage = TelemetryStorage.SingleTable,
            MainConnectionString = connection,
            TelemetryConnectionString = connection,
            BlobStorageConnectionString = $"disk://path={Path.Combine(directory, "BlobStorage")}",
            MqttBrokerPort = 0,
            MqttTls = ca,
            CertificateStateDirectory = certificateDirectory,
            CoapPort = 0
        }, services =>
        {
            var logger = new MqttNetEventLogger();
            logger.LogMessagePublished += (_, message) =>
            {
                if (message.LogMessage.Exception is { } exception)
                {
                    Console.Error.WriteLine($"MQTT listener exception: {exception}");
                }
            };
            services.AddSingleton<IMqttNetLogger>(logger);
        });

        const string overviewPath = "/api/Certificates/Overview";
        using (var setup = app.CreateClient())
        {
            await app.LoginAsync(setup);
            var before = await setup.GetFromJsonAsync<ApiResult<CertificateOverviewDto>>(overviewPath, token);
            Assert.True(before?.Data?.Root.CanEnable);
            using var enabledResponse = await setup.PostAsJsonAsync("/api/Certificates/EnableTls", new { domain = "LOCALHOST." }, token);
            var enabled = await enabledResponse.Content.ReadFromJsonAsync<ApiResult<CertificateTlsSettingsDto>>(token);
            Assert.Equal((int)ApiCode.Success, enabled?.Code);
            Assert.Equal("mqtts://localhost", enabled?.Data?.Domain);
            var pending = await setup.GetFromJsonAsync<ApiResult<CertificateOverviewDto>>(overviewPath, token);
            Assert.True(pending?.Data?.Root.RestartRequired);
            Assert.False(pending?.Data?.Root.Enabled);
        }

        await app.RestartApplicationForTestAsync();
        using var http = app.CreateClient();
        await app.LoginAsync(http);
        var active = await http.GetFromJsonAsync<ApiResult<CertificateOverviewDto>>(overviewPath, token);
        Assert.True(active?.Data?.Root.Enabled);
        Assert.False(active?.Data?.Root.RestartRequired);
        var deviceResult = await app.CreateDeviceAsync(http, "MQTT certificate integration fixture");
        Assert.Equal((int)ApiCode.Success, deviceResult.Code);
        var device = Assert.IsType<Device>(deviceResult.Data);
        using var issuedResponse = await http.PostAsJsonAsync($"/api/Certificates/{device.Id}/Issue", new { profile = "x509-rsa" }, token);
        issuedResponse.EnsureSuccessStatusCode();
        var issued = Assert.IsType<ApiResult<CertificateRowDto>>(await issuedResponse.Content.ReadFromJsonAsync<ApiResult<CertificateRowDto>>(token));
        Assert.Equal((int)ApiCode.Success, issued.Code);
        var fingerprint = Assert.IsType<CertificateRowDto>(issued.Data).Fingerprint;

        await using var dbScope = app.Services.CreateAsyncScope();
        var db = dbScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var identity = await db.DeviceIdentities.AsNoTracking().SingleAsync(identity => identity.DeviceId == device.Id, token);
        Assert.True(DeviceCertificateStore.TryRead(identity.IdentityValue, out var material));
        using var pem = X509Certificate2.CreateFromPem(material.PublicKey, material.PrivateKey);
        using var cert = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        using var trust = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Path.Combine(certificateDirectory, "ca.crt"), token));
        Assert.Equal(fingerprint, cert.Thumbprint);

        var options = new MqttClientOptionsBuilder()
            .WithClientId($"cert-e2e-{device.Id:N}")
            .WithTcpServer("localhost", ca.TlsPort)
            .WithTlsOptions(tls => tls.UseTls()
                .WithSslProtocols(SslProtocols.Tls12)
                .WithTrustChain(new X509Certificate2Collection(trust))
                .WithClientCertificates(new X509Certificate2Collection(cert)))
            .WithCleanSession()
            .Build();

        var auditQuery = db.AuditLog.AsNoTracking().Where(log => log.ObjectID == device.Id
            && log.ActionName == MQTTService.CertificateAuthenticationAction);
        using var mqtt = new MqttClientFactory().CreateMqttClient();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mqtt.DisconnectedAsync += _ =>
        {
            disconnected.TrySetResult();
            return Task.CompletedTask;
        };
        var connected = await mqtt.ConnectAsync(options, token);
        Assert.Equal(MqttClientConnectResultCode.Success, connected.ResultCode);
        var authentication = await auditQuery.SingleAsync(token);
        Assert.Equal(fingerprint, authentication.ActionData);
        Assert.Equal("认证通过", authentication.ActionResult);

        using var revokedResponse = await http.PostAsJsonAsync($"/api/Certificates/{device.Id}/Revoke",
            new { expectedFingerprint = fingerprint, reason = "集成测试吊销" }, token);
        revokedResponse.EnsureSuccessStatusCode();
        var revoked = Assert.IsType<ApiResult<CertificateRowDto>>(await revokedResponse.Content.ReadFromJsonAsync<ApiResult<CertificateRowDto>>(token));
        Assert.Equal((int)ApiCode.Success, revoked.Code);
        Assert.Equal("revoked", Assert.IsType<CertificateRowDto>(revoked.Data).Status);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(8), token);

        var reconnect = await mqtt.ConnectAsync(options, token);
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, reconnect.ResultCode);
        Assert.Equal(1, await auditQuery.CountAsync(token));
    }
}
