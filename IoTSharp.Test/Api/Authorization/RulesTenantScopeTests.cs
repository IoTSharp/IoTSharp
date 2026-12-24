#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Controllers;
using IoTSharp.Data;
using IoTSharp.Models;
using IoTSharp.Models.Rule;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>
/// 回归验证规则图保存入口的租户和客户范围。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class RulesTenantScopeTests
{
    private readonly AppFixture _fixture;

    /// <summary>使用应用测试夹具创建规则保存授权测试。</summary>
    public RulesTenantScopeTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>
    /// 其他租户的规则 ID 不能触发规则定义覆盖、流程停用或节点插入。
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task RuleDiagramEndpoints_RejectCrossTenantWrites()
    {
        var seeded = await SeedAsync();
        using var scope = _fixture.Services.CreateScope();
        var controller = CreateController<RulesController>(scope.ServiceProvider,
            Principal(seeded.TenantA.Id, seeded.CustomerA.Id, UserRole.TenantAdmin));

        var save = controller.SaveDiagram(new ModelWorkFlow
        {
            Xml = "<attacker />",
            Biz = JsonSerializer.Serialize(new Activity { RuleId = seeded.ForeignRule.RuleId })
        });
        Assert.Equal((int)ApiCode.CantFindObject, save.Code);
        Assert.False(save.Data);

        var saveV = controller.SaveDiagramV(new ModelDiagram
        {
            RuleId = seeded.ForeignRule.RuleId,
            nodes = [],
            lines = []
        });
        Assert.Equal((int)ApiCode.CantFindObject, saveV.Code);
        Assert.False(saveV.Data);

        using var verificationScope = _fixture.Services.CreateScope();
        var context = verificationScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var foreignRule = await context.FlowRules.SingleAsync(item => item.RuleId == seeded.ForeignRule.RuleId);
        var foreignFlow = await context.Flows.SingleAsync(item => item.FlowId == seeded.ForeignFlow.FlowId);
        Assert.Equal("foreign-definition", foreignRule.DefinitionsXml);
        Assert.Equal(seeded.ForeignCreator, foreignRule.Creator);
        Assert.Equal(seeded.ForeignCreateId, foreignRule.CreateId);
        Assert.Equal(1, foreignFlow.FlowStatus);
    }

    /// <summary>
    /// 当前租户可以继续保存自己的规则图，且新流程仍继承规则的归属。
    /// </summary>
    [Fact(Timeout = 30000)]
    public async Task RuleDiagramEndpoints_AllowOwnTenantWrites()
    {
        var seeded = await SeedAsync();
        using var scope = _fixture.Services.CreateScope();
        var controller = CreateController<RulesController>(scope.ServiceProvider,
            Principal(seeded.TenantA.Id, seeded.CustomerA.Id, UserRole.TenantAdmin));

        var save = controller.SaveDiagram(new ModelWorkFlow
        {
            Xml = "<owner />",
            Biz = JsonSerializer.Serialize(new Activity { RuleId = seeded.OwnRule.RuleId })
        });
        Assert.Equal((int)ApiCode.Success, save.Code);
        Assert.True(save.Data);

        var saveV = controller.SaveDiagramV(new ModelDiagram
        {
            RuleId = seeded.OwnRule.RuleId,
            nodes = [],
            lines = []
        });
        Assert.Equal((int)ApiCode.Success, saveV.Code);
        Assert.True(saveV.Data);

        using var verificationScope = _fixture.Services.CreateScope();
        var context = verificationScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var ownRule = await context.FlowRules.SingleAsync(item => item.RuleId == seeded.OwnRule.RuleId);
        var ownFlow = await context.Flows.SingleAsync(item => item.FlowId == seeded.OwnFlow.FlowId);
        Assert.Equal("<owner />", ownRule.DefinitionsXml);
        Assert.Equal(-1, ownFlow.FlowStatus);
        Assert.Equal(seeded.TenantA.Id, (await context.FlowRules.Include(item => item.Tenant)
            .SingleAsync(item => item.RuleId == seeded.OwnRule.RuleId)).Tenant.Id);
        Assert.Equal(seeded.CustomerA.Id, (await context.FlowRules.Include(item => item.Customer)
            .SingleAsync(item => item.RuleId == seeded.OwnRule.RuleId)).Customer.Id);
    }

    /// <summary>复用真实控制器依赖并附加测试用户的租户和客户 claim。</summary>
    private static TController CreateController<TController>(IServiceProvider services, ClaimsPrincipal principal)
        where TController : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<TController>(services);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
        return controller;
    }

    /// <summary>构造与正式授权扩展使用相同类型的租户、客户和角色 claim。</summary>
    private static ClaimsPrincipal Principal(Guid tenant, Guid customer, UserRole role)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Role, role.ToString()),
            new(IoTSharpClaimTypes.Tenant, tenant.ToString()),
            new(IoTSharpClaimTypes.Customer, customer.ToString())
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    /// <summary>每个测试创建两个租户、两个客户及其规则和流程。</summary>
    private async Task<SeededRules> SeedAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenantA = new Tenant { Name = $"rules-tenant-a-{Guid.NewGuid():N}" };
        var tenantB = new Tenant { Name = $"rules-tenant-b-{Guid.NewGuid():N}" };
        var customerA = new Customer { Name = "rules-customer-a", Tenant = tenantA };
        var customerB = new Customer { Name = "rules-customer-b", Tenant = tenantB };
        var ownCreateId = Guid.NewGuid();
        var foreignCreateId = Guid.NewGuid();
        var foreignCreator = Guid.NewGuid().ToString();
        var ownRule = new FlowRule
        {
            Name = "own-rule",
            DefinitionsXml = "own-definition",
            Creator = "own-creator",
            CreateId = ownCreateId,
            RuleStatus = 1,
            Tenant = tenantA,
            Customer = customerA
        };
        var foreignRule = new FlowRule
        {
            Name = "foreign-rule",
            DefinitionsXml = "foreign-definition",
            Creator = foreignCreator,
            CreateId = foreignCreateId,
            RuleStatus = 1,
            Tenant = tenantB,
            Customer = customerB
        };
        var ownFlow = new Flow
        {
            FlowRule = ownRule,
            Flowname = "own-flow",
            bpmnid = "own-node",
            FlowStatus = 1,
            CreateId = ownCreateId,
            CreateDate = DateTime.UtcNow,
            Createor = Guid.NewGuid(),
            Tenant = tenantA,
            Customer = customerA
        };
        var foreignFlow = new Flow
        {
            FlowRule = foreignRule,
            Flowname = "foreign-flow",
            bpmnid = "foreign-node",
            FlowStatus = 1,
            CreateId = foreignCreateId,
            CreateDate = DateTime.UtcNow,
            Createor = Guid.NewGuid(),
            Tenant = tenantB,
            Customer = customerB
        };

        context.Tenant.AddRange(tenantA, tenantB);
        context.Customer.AddRange(customerA, customerB);
        context.FlowRules.AddRange(ownRule, foreignRule);
        context.Flows.AddRange(ownFlow, foreignFlow);
        await context.SaveChangesAsync();
        return new SeededRules(tenantA, tenantB, customerA, customerB, ownRule, foreignRule, ownFlow, foreignFlow,
            foreignCreator, foreignCreateId);
    }

    /// <summary>封装规则授权测试所需的持久化对象和原始值。</summary>
    private sealed record SeededRules(
        Tenant TenantA,
        Tenant TenantB,
        Customer CustomerA,
        Customer CustomerB,
        FlowRule OwnRule,
        FlowRule ForeignRule,
        Flow OwnFlow,
        Flow ForeignFlow,
        string ForeignCreator,
        Guid ForeignCreateId);
}
