#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.McpTools;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>验证 MCP 设备查询的租户、客户和软删除边界。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class DeviceMcpScopeTests
{
    private readonly AppFixture _fixture;

    /// <summary>验证 DeviceMcpScopeTests 对应的测试场景。</summary>
    public DeviceMcpScopeTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>客户和租户 key 使用标量归属过滤设备，孤儿 key 失败关闭。</summary>
    [Fact(Timeout = 30000)]
    public async Task QueryByApiKey_UsesOwnerIds_HidesDeletedAndFailsClosed()
    {
        var customerKey = $"customer-key-{Guid.NewGuid():N}";
        var tenantKey = $"tenant-key-{Guid.NewGuid():N}";
        var orphanKey = $"orphan-key-{Guid.NewGuid():N}";

        using var scope = _fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenantA = new Tenant
        {
            Name = $"mcp-tenant-a-{Guid.NewGuid():N}",
            Email = $"mcp-tenant-a-{Guid.NewGuid():N}@example.test",
            AISettings = new AISettings
            {
                Name = "mcp-tenant-a-settings",
                MCP_API_KEY = tenantKey,
                Role = UserRole.TenantAdmin,
                Enable = true
            }
        };
        var tenantB = new Tenant
        {
            Name = $"mcp-tenant-b-{Guid.NewGuid():N}",
            Email = $"mcp-tenant-b-{Guid.NewGuid():N}@example.test"
        };
        var customerA = new Customer
        {
            Name = $"mcp-customer-a-{Guid.NewGuid():N}",
            Email = $"mcp-customer-a-{Guid.NewGuid():N}@example.test",
            Tenant = tenantA,
            AISettings = new AISettings
            {
                Name = "mcp-customer-a-settings",
                MCP_API_KEY = customerKey,
                Role = UserRole.CustomerAdmin,
                Enable = true
            }
        };
        var customerDevice = new Device
        {
            Name = "same-name",
            DeviceType = DeviceType.Device,
            Tenant = tenantA,
            TenantId = tenantA.Id,
            Customer = customerA,
            CustomerId = customerA.Id
        };
        var tenantDevice = new Device
        {
            Name = "tenant-device",
            DeviceType = DeviceType.Device,
            Tenant = tenantA,
            TenantId = tenantA.Id
        };
        var deletedDevice = new Device
        {
            Name = "deleted-device",
            DeviceType = DeviceType.Device,
            Tenant = tenantA,
            Customer = customerA,
            TenantId = tenantA.Id,
            CustomerId = customerA.Id,
            Deleted = true
        };
        var otherTenantDevice = new Device
        {
            Name = "same-name",
            DeviceType = DeviceType.Device,
            Tenant = tenantB,
            TenantId = tenantB.Id
        };
        var orphanSettings = new AISettings
        {
            Name = "mcp-orphan-settings",
            MCP_API_KEY = orphanKey,
            Role = UserRole.CustomerAdmin,
            Enable = true
        };

        context.AddRange(tenantA, tenantB, customerA, customerDevice, tenantDevice, deletedDevice,
            otherTenantDevice, orphanSettings,
            new AttributeLatest
            {
                DeviceId = customerDevice.Id,
                Catalog = DataCatalog.TelemetryLatest,
                KeyName = "telemetry-only",
                Type = DataType.String,
                Value_String = "must-not-be-read-as-an-attribute"
            });
        await context.SaveChangesAsync();

        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext()
        };
        var tool = new DeviceTool(context, httpContextAccessor);
        var customerDeviceIds = tool.QueryByApiKey(customerKey).Select(device => device.Id).ToList();
        var tenantDeviceIds = tool.QueryByApiKey(tenantKey).Select(device => device.Id).ToList();

        Assert.Contains(customerDevice.Id, customerDeviceIds);
        Assert.DoesNotContain(deletedDevice.Id, customerDeviceIds);
        Assert.DoesNotContain(tenantDevice.Id, customerDeviceIds);
        Assert.Contains(customerDevice.Id, tenantDeviceIds);
        Assert.Contains(tenantDevice.Id, tenantDeviceIds);
        Assert.DoesNotContain(otherTenantDevice.Id, tenantDeviceIds);
        Assert.DoesNotContain(deletedDevice.Id, tenantDeviceIds);
        Assert.Throws<UnauthorizedAccessException>(() => tool.QueryByApiKey(orphanKey).ToList());

        httpContextAccessor.HttpContext!.Request.RouteValues["api_key"] = customerKey;
        var attributes = tool.GetDeviceAttributesById(customerDevice.Id, null!);
        Assert.DoesNotContain("telemetry-only", attributes.Keys);
        Assert.Null(tool.GetDeviceAttributeById(customerDevice.Id, "telemetry-only", null!));
    }
}
