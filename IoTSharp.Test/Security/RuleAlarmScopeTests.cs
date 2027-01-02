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
            db.Device.Add(new Device { Id = id, Name = name, Tenant = tenant, Customer = customer, DeviceType = DeviceType.Device });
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
        await PublishAsync(otherTenant.Id, foreign.Id, "ignored");
        Assert.Equal("owner", (await alarms.SingleAsync()).AlarmDetail);
    }

    /// <summary>直接运行持久化的规则图和单节点测试，只有队列由测试接管。</summary>
    [Theory(Timeout = 30000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnginePassesRuleOwnershipWithoutDeviceContext(bool singleNode)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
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
