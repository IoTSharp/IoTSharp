#nullable enable

using System;
using System.Security.Cryptography;
using System.Text;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.FlowRuleEngine;
using Xunit;

namespace IoTSharp.Test.Security;

/// <summary>验证宿主脚本必须经过部署配置批准，且批准绑定源码摘要。</summary>
public sealed class RuleScriptPolicyTests
{
    [Fact]
    public void HostScriptWithoutApproval_IsDenied()
    {
        var node = new Flow
        {
            FlowId = Guid.NewGuid(),
            NodeProcessScriptType = "csharp",
            NodeProcessScript = "return input;"
        };

        Assert.False(RuleScriptPolicy.CanExecute(new AppSettings(), node));
    }

    [Fact]
    public void ApprovedHostScript_IsBoundToExactSourceDigest()
    {
        var node = new Flow
        {
            FlowId = Guid.NewGuid(),
            NodeProcessScriptType = "python",
            NodeProcessScript = "output = input"
        };
        var settings = new AppSettings();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.NodeProcessScript)));
        settings.ApprovedRuleScripts[node.FlowId] = $"python:{digest}";

        Assert.True(RuleScriptPolicy.CanExecute(settings, node));
        node.NodeProcessScript += "\noutput['changed'] = True";
        Assert.False(RuleScriptPolicy.CanExecute(settings, node));
    }

    [Theory]
    [InlineData("javascript")]
    [InlineData("sql")]
    [InlineData("executor")]
    public void RestrictedJsonEngines_DoNotRequireHostApproval(string engine)
    {
        var node = new Flow
        {
            FlowId = Guid.NewGuid(),
            NodeProcessScriptType = engine,
            NodeProcessScript = "return input;"
        };

        Assert.True(RuleScriptPolicy.CanExecute(new AppSettings(), node));
    }
}
