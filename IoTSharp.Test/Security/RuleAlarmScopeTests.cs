using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus;
using IoTSharp.TaskActions;
using IoTSharp.Test.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Security;

/// <summary>检查规则和事件总线之间的告警归属，覆盖名称和 ID 两种寻址方式。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class RuleAlarmScopeTests(AppFixture fixture)
{
    [Theory(Timeout = 30000)]
    [InlineData(OriginatorType.Device, false)]
    [InlineData(OriginatorType.Device, true)]
    [InlineData(OriginatorType.Gateway, false)]
    [InlineData(OriginatorType.Gateway, true)]
    [InlineData(OriginatorType.Asset, false)]
    [InlineData(OriginatorType.Asset, true)]
    public async Task ConsumerEnforcesPersistedOwnership(OriginatorType type, bool byId)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var subscriber = scope.ServiceProvider.GetRequiredService<ISubscriber>();
        var name = $"alarm-{Guid.NewGuid():N}";
        var tenant = new Tenant { Name = name };
        var customer = new Customer { Name = name, Tenant = tenant };
        var otherCustomer = new Customer { Name = name + "-2", Tenant = tenant };
        var otherTenant = new Tenant { Name = name + "-3" };
        var foreign = new Customer { Name = name + "-3", Tenant = otherTenant };
        db.Customer.AddRange(customer, otherCustomer, foreign);
        var id = Guid.NewGuid();
        if (type == OriginatorType.Asset)
            db.Assets.Add(new Asset { Id = id, Name = name, Tenant = tenant, Customer = customer });
        else
            db.Device.Add(new Device
            {
                Id = id, Name = name, Tenant = tenant, Customer = customer,
                DeviceType = type == OriginatorType.Gateway ? DeviceType.Gateway : DeviceType.Device
            });
        await db.SaveChangesAsync();

        async Task PublishAsync(Guid tenantId, Guid customerId, string detail)
        {
            var queue = new ControlledPublisher();
            queue.Confirmation.SetResult();
            var output = await new PublishAlarmDataTask(queue).ExecuteAsync(new TaskActionInput
            {
                TenantId = tenantId, CustomerId = customerId,
                Input = JsonSerializer.Serialize(new CreateAlarmDto
                {
                    OriginatorType = type, OriginatorName = byId ? id.ToString("D") : name,
                    AlarmType = name, AlarmDetail = detail, Serverity = ServerityLevel.Warning,
                    SourceTenantId = tenant.Id, SourceCustomerId = customer.Id
                })
            });
            Assert.True(output.ExecutionStatus);
            var message = Assert.Single(queue.Alarms);
            Assert.Equal(tenantId, message.SourceTenantId);
            Assert.Equal(customerId, message.SourceCustomerId);
            var copy = JsonSerializer.Deserialize<CreateAlarmDto>(JsonSerializer.Serialize(message));
            await subscriber.OccurredAlarm(copy);
        }

        var alarms = db.Alarms.AsNoTracking().Where(a => a.OriginatorId == id);
        await PublishAsync(otherTenant.Id, foreign.Id, "other tenant");
        await PublishAsync(tenant.Id, otherCustomer.Id, "other customer");
        await subscriber.OccurredAlarm(new CreateAlarmDto
        {
            OriginatorName = id.ToString("D"), OriginatorType = type, AlarmType = name
        });
        Assert.False(await alarms.AnyAsync());
        await PublishAsync(tenant.Id, customer.Id, "owner");
        var created = await alarms.SingleAsync();
        Assert.Equal(type, created.OriginatorType);
        await PublishAsync(otherTenant.Id, foreign.Id, "ignored");
        await PublishAsync(tenant.Id, otherCustomer.Id, "also ignored");
        Assert.Equal("owner", (await alarms.SingleAsync()).AlarmDetail);
        await PublishAsync(tenant.Id, customer.Id, "updated by owner");
        var updated = await alarms.SingleAsync();
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("updated by owner", updated.AlarmDetail);
    }

    /// <summary>创建归属一致的规则图和告警任务，供整图执行与单节点测试共用。</summary>
    private static async Task<(FlowRule Rule, Flow Alarm)> SeedAlarmRuleAsync(ApplicationDbContext db)
    {
        var tenant = new Tenant { Name = $"rule-{Guid.NewGuid():N}" };
        var customer = new Customer { Name = tenant.Name, Tenant = tenant };
        var rule = new FlowRule
        {
            Name = tenant.Name, DefinitionsXml = "test", Creator = "test", CreateId = Guid.NewGuid(),
            RuleStatus = 1, Tenant = tenant, Customer = customer
        };
        Flow Node(string key, string kind) => new()
        {
            FlowRule = rule, Flowname = key, bpmnid = key, FlowType = kind, FlowStatus = 1,
            CreateId = rule.CreateId, CreateDate = DateTime.UtcNow, Createor = Guid.NewGuid(),
            Tenant = tenant, Customer = customer
        };
        var start = Node("start", "bpmn:StartEvent");
        var link = Node("link", "bpmn:SequenceFlow");
        link.SourceId = start.bpmnid;
        var alarm = Node("alarm", "bpmn:Task");
        link.TargetId = alarm.bpmnid;
        alarm.NodeProcessClass = typeof(PublishAlarmDataTask).FullName;
        alarm.NodeProcessScriptType = "executor";
        db.Flows.AddRange(start, link, alarm);
        await db.SaveChangesAsync();
        return (rule, alarm);
    }

    /// <summary>直接运行持久化的规则图和单节点测试，只有队列由测试接管。</summary>
    [Theory(Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnginePassesRuleOwnershipWithoutDeviceContext(bool singleNode)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (rule, alarm) = await SeedAlarmRuleAsync(db);
        var tenant = rule.Tenant;
        var customer = rule.Customer;
        var queue = new ControlledPublisher();
        queue.Confirmation.SetResult();
        using var actions = new ServiceCollection().AddSingleton<IPublisher>(queue)
            .AddTransient<PublishAlarmDataTask>().BuildServiceProvider();
        using var helper = ActivatorUtilities.CreateInstance<IoTSharp.FlowRuleEngine.TaskExecutorHelper>(
            scope.ServiceProvider, actions.GetRequiredService<IServiceScopeFactory>());
        var engine = ActivatorUtilities.CreateInstance<IoTSharp.FlowRuleEngine.FlowRuleProcessor>(scope.ServiceProvider, helper);
        var input = new CreateAlarmDto
        {
            OriginatorName = "local", OriginatorType = OriginatorType.Device, AlarmType = "temperature",
            SourceTenantId = Guid.NewGuid(), SourceCustomerId = Guid.NewGuid()
        };
        if (singleNode)
            Assert.True((await engine.TestScript(rule.RuleId, alarm.FlowId, JsonSerializer.Serialize(input))).IsExecuted);
        else
            await engine.RunFlowRules(rule.RuleId, input, Guid.Empty, FlowRuleRunType.TestPurpose, null);
        var message = Assert.Single(queue.Alarms);
        Assert.Equal(tenant.Id, message.SourceTenantId);
        Assert.Equal(customer.Id, message.SourceCustomerId);
    }

    /// <summary>正常执行后改变持久化归属，旧图不得以新归属发布告警。无效归属也不能用于节点测试。</summary>
    [Theory(Timeout = 30000)]
    [InlineData("reassigned")]
    [InlineData("mismatched")]
    [InlineData("deleted")]
    public async Task EngineRejectsStaleOrInvalidAlarmOwnership(string change)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var (rule, alarm) = await SeedAlarmRuleAsync(db);
        var tenant = rule.Tenant;
        var customer = rule.Customer;

        var queue = new ControlledPublisher();
        queue.Confirmation.SetResult();
        using var actions = new ServiceCollection().AddSingleton<IPublisher>(queue)
            .AddTransient<PublishAlarmDataTask>().BuildServiceProvider();
        using var helper = ActivatorUtilities.CreateInstance<IoTSharp.FlowRuleEngine.TaskExecutorHelper>(
            scope.ServiceProvider, actions.GetRequiredService<IServiceScopeFactory>());
        var engine = ActivatorUtilities.CreateInstance<IoTSharp.FlowRuleEngine.FlowRuleProcessor>(scope.ServiceProvider, helper);
        var input = new CreateAlarmDto { OriginatorName = "local", OriginatorType = OriginatorType.Device, AlarmType = "temperature" };
        await engine.RunFlowRules(rule.RuleId, input, Guid.Empty, FlowRuleRunType.Normal, null);
        Assert.Single(queue.Alarms);

        if (change == "reassigned")
            rule.Customer = db.Customer.Add(new Customer { Name = tenant.Name + "-new", Tenant = tenant }).Entity;
        else if (change == "mismatched")
            customer.Tenant = db.Tenant.Add(new Tenant { Name = tenant.Name + "-other" }).Entity;
        else
            customer.Deleted = true;
        await db.SaveChangesAsync();

        await engine.RunFlowRules(rule.RuleId, input, Guid.Empty, FlowRuleRunType.Normal, null);
        Assert.False((await engine.TestScript(rule.RuleId, alarm.FlowId, JsonSerializer.Serialize(input))).IsExecuted);
        Assert.Single(queue.Alarms);
        Assert.Equal(1, await db.BaseEvents.CountAsync(e => e.FlowRule.RuleId == rule.RuleId));
    }

    [Fact(Timeout = 5000)]
    public async Task RuleWithoutScopeCannotPublish()
    {
        var publisher = new ControlledPublisher();
        publisher.Confirmation.SetResult();
        var output = await new PublishAlarmDataTask(publisher).ExecuteAsync(new TaskActionInput { Input = "{}" });
        Assert.False(output.ExecutionStatus);
        Assert.Empty(publisher.Alarms);
    }
}
