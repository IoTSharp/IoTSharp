#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Controllers;
using IoTSharp.Data;
using IoTSharp.EventBus;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IoTSharp.Test.Devices;

/// <summary>使用独立设备凭据和可控制回执的发布方，验证 HTTP 上报成功的边界。</summary>
public sealed class DeviceHttpUploadTests
{
    private const string Token = "test-device-access-token";

    /// <summary>数据确认前不能返回成功。确认后即使活动通知失败，也不应要求设备重发。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Upload_WaitsForDataConfirmation_AndKeepsReceiptOnActivityFailure(bool telemetry, bool failActivity)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var services = CreateServices();
        var queue = new ControlledPublisher { FailActivity = failActivity };
        var controller = await CreateControllerAsync(services, queue, timeout.Token);
        var response = UploadAsync(controller, telemetry, Token);
        Assert.False(response.IsCompleted);
        Assert.Empty(queue.Activities);
        queue.Confirmation.SetResult();
        var result = Assert.IsType<OkObjectResult>(await response.WaitAsync(timeout.Token));
        var body = Assert.IsAssignableFrom<ApiResult>(result.Value);
        Assert.Equal((int)ApiCode.Success, body.Code);
        Assert.Equal("OK", body.Msg);
        if (telemetry)
            Assert.Null(Assert.IsType<ApiResult<Dictionary<string, string>>>(body).Data);
        else
            Assert.IsType<ApiResult>(body);
        var report = Assert.Single(queue.Reports);
        var expected = telemetry ? DataCatalog.TelemetryData : DataCatalog.AttributeData;
        Assert.Equal(expected, report.Route);
        Assert.Equal(expected, report.Message.DataCatalog);
        Assert.Equal(DataSide.ClientSide, report.Message.DataSide);
        Assert.Equal(23, report.Message.MsgBody["value"]);
        Assert.Equal((report.Message.DeviceId, ActivityStatus.Activity), Assert.Single(queue.Activities));
    }

    /// <summary>发布被拒和超时均不返回成功，不自动重发，也不向设备暴露异常详情。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Upload_UnconfirmedData_ReturnsUnavailableWithoutRetry(bool telemetry, bool timedOut)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var services = CreateServices();
        var queue = new ControlledPublisher();
        var controller = await CreateControllerAsync(services, queue, timeout.Token);
        var response = UploadAsync(controller, telemetry, Token);
        queue.Confirmation.SetException(timedOut ? new TimeoutException(Token) : new InvalidOperationException(Token));
        var result = Assert.IsType<ObjectResult>(await response.WaitAsync(timeout.Token));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        var body = Assert.IsAssignableFrom<ApiResult>(result.Value);
        Assert.Equal((int)ApiCode.Exception, body.Code);
        Assert.DoesNotContain(Token, body.Msg);
        Assert.Single(queue.Reports);
        Assert.Empty(queue.Activities);
    }

    /// <summary>无效令牌保持原有设备验证响应，不能触发任何发布。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Upload_InvalidToken_KeepsDeviceNotFoundResponse(bool telemetry)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var services = CreateServices();
        var queue = new ControlledPublisher();
        var controller = await CreateControllerAsync(services, queue, timeout.Token);
        var result = Assert.IsType<OkObjectResult>(await UploadAsync(controller, telemetry, "invalid").WaitAsync(timeout.Token));
        Assert.Equal((int)ApiCode.NotFoundDevice, Assert.IsAssignableFrom<ApiResult>(result.Value).Code);
        Assert.Empty(queue.Reports);
        Assert.Empty(queue.Activities);
    }

    private static async Task<ActionResult> UploadAsync(DevicesController controller, bool telemetry, string token)
    {
        var values = new Dictionary<string, object> { ["value"] = 23 };
        return telemetry
            ? (await controller.Telemetry(token, values)).Result!
            : (await controller.Attributes(token, values)).Result!;
    }

    /// <summary>HTTP 告警仅沿用令牌匹配到的设备及其归属。</summary>
    [Fact(Timeout = 10000)]
    public async Task AlarmUsesTokenOwnership()
    {
        using var services = CreateServices();
        var queue = new ControlledPublisher();
        queue.Confirmation.SetResult();
        var controller = await CreateControllerAsync(services, queue, CancellationToken.None);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        await controller.Alarm(Token, new DeviceAlarmDto { AlarmType = "temperature" });
        var alarm = Assert.Single(queue.Alarms);
        var source = Assert.Single(services.GetRequiredService<ApplicationDbContext>().Device.Local);
        Assert.Equal(source.Id.ToString("D"), alarm.OriginatorName);
        Assert.Equal(source.TenantId, alarm.SourceTenantId);
        Assert.Equal(source.CustomerId, alarm.SourceCustomerId);
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        ControlledPublisher.AddDeviceDatabase(services);
        return services.BuildServiceProvider();
    }

    private static async Task<DevicesController> CreateControllerAsync(IServiceProvider services, IPublisher queue, CancellationToken token)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var device = new Device { Id = Guid.NewGuid(), Name = "http-device", DeviceType = DeviceType.Device, Timeout = 300 };
        device.Tenant = new Tenant { Name = "http-tenant" };
        device.Customer = new Customer { Name = "http-customer", Tenant = device.Tenant };
        device.DeviceIdentity = new DeviceIdentity
        {
            Id = Guid.NewGuid(), Device = device, DeviceId = device.Id,
            IdentityType = IdentityType.AccessToken, IdentityId = Token
        };
        db.Device.Add(device);
        db.DeviceIdentities.Add(device.DeviceIdentity);
        await db.SaveChangesAsync(token);
        return new DevicesController(null!, null!, NullLogger<DevicesController>.Instance, null!, db, null!, null!,
            Options.Create(new AppSettings()), queue, services.GetRequiredService<IEasyCachingProviderFactory>(),
            null!, services.GetRequiredService<IServiceScopeFactory>(), NullLoggerFactory.Instance);
    }

}
