using IoTSharp.Test;
using System;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.EventBus;
using Xunit;

namespace IoTSharp.Test.Runtime.EventBus;

/// <summary>集中验证 EventBusOptionTests 相关的测试行为。</summary>
public class EventBusOptionTests
{
    /// <summary>验证 RunRules_WhenNoHandlerRegistered_CompletesWithoutThrowing 对应的测试场景。</summary>
    [Fact]
    public async Task RunRules_WhenNoHandlerRegistered_CompletesWithoutThrowing()
    {
        var option = new EventBusOption();

        await option.RunRules(Guid.NewGuid(), new object(), EventType.Telemetry);
    }
}
