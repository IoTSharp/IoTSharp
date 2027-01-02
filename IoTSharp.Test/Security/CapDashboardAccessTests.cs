using System;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.EventBus;
using IoTSharp.EventBus.CAP;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Security;

/// <summary>在进程内启动真实 CAP 面板，仅替换测试身份来源。</summary>
public sealed class CapDashboardAccessTests
{
    [Theory(Timeout = 30000)]
    [InlineData(true, "/cap/api/ping", null, HttpStatusCode.Unauthorized)]
    [InlineData(true, "/cap/api/stats", null, HttpStatusCode.Unauthorized)]
    [InlineData(true, "/cap/api/health", null, HttpStatusCode.Unauthorized)]
    [InlineData(true, "/cap/index.html", null, HttpStatusCode.Unauthorized)]
    [InlineData(true, "/cap/api/ping", "NormalUser", HttpStatusCode.Forbidden)]
    [InlineData(true, "/CAP/api/ping/", "TenantAdmin", HttpStatusCode.Forbidden)]
    // 未指定目标时 CAP 返回 502。另用本地面板首页确认管理员可以正常访问。
    [InlineData(true, "/cap/api/ping", "SystemAdmin", HttpStatusCode.BadGateway)]
    [InlineData(true, "/cap/index.html", "SystemAdmin", HttpStatusCode.OK)]
    [InlineData(true, "/cap/api/ping", "TenantAdmin", HttpStatusCode.Forbidden)]
    [InlineData(true, "/cap", null, HttpStatusCode.Unauthorized)]
    [InlineData(true, "/capacity", null, HttpStatusCode.NotFound)]
    [InlineData(false, "/cap/api/ping", null, HttpStatusCode.NotFound)]
    [InlineData(false, "/cap/index.html", "SystemAdmin", HttpStatusCode.NotFound)]
    [InlineData(true, "/cap/api/ping", null, HttpStatusCode.Unauthorized, (EventBusFramework)99)]
    public async Task DashboardRequiresSystemAdmin(bool enabled, string path, string role, HttpStatusCode expected,
        EventBusFramework framework = EventBusFramework.CAP)
    {
        var builder = new WebHostBuilder().ConfigureServices(services =>
        {
            services.AddRouting();
            services.AddAuthentication();
            services.AddAuthorization();
            services.AddEventBus(options =>
            {
                options.AppSettings = new AppSettings
                {
                    EventBus = framework, EnableCapDashboard = enabled,
                    EventBusStore = EventBusStore.InMemory, EventBusMQ = EventBusMQ.InMemory
                };
                options.HealthChecks = services.AddHealthChecks();
                options.UserCAP();
            });
        }).Configure(app =>
        {
            app.UseRouting();
            app.UseAuthentication();
            app.Use(async (context, next) =>
            {
                if (role != null)
                    context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
                await next(context);
            });
            app.UseCAPEventBus();
            app.UseAuthorization();
            app.UseEndpoints(_ => { });
        });
        using var server = new TestServer(builder);
        using var client = server.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        using var response = await client.GetAsync(path);
        Assert.Equal(expected, response.StatusCode);
    }
}
