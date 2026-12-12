#nullable enable

using System;
using System.Text.Json;
using IoTSharp.Controllers.Models;
using Xunit;

namespace IoTSharp.Test.Api.Rules;

/// <summary>验证告警和规则事件列表共用查询参数的兼容行为。</summary>
public sealed class QueryContractTests
{
    /// <summary>验证空字符串规则 ID 作为未筛选条件读取。</summary>
    [Fact]
    public void EventParam_EmptyRuleId_IsNullAndLimitIsNormalized()
    {
        var value = JsonSerializer.Deserialize<EventParam>("{\"ruleId\":\"\",\"limit\":0,\"offset\":-2}", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(value);
        Assert.Null(value!.RuleId);
        Assert.Equal(10, value.Limit);
        Assert.Equal(-2, value.Offset);
    }

    /// <summary>验证有效规则 ID 保持原值，避免兼容转换器吞掉真实筛选。</summary>
    [Fact]
    public void EventParam_ValidRuleId_IsPreserved()
    {
        var ruleId = Guid.NewGuid();
        var value = JsonSerializer.Deserialize<EventParam>($"{{\"ruleId\":\"{ruleId:D}\"}}", new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(ruleId, value!.RuleId);
        Assert.Equal(10, value.Limit);
    }
}
