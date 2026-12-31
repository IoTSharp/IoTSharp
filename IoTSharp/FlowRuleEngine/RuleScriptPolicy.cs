using System;
using System.Security.Cryptography;
using System.Text;
using IoTSharp.Contracts;
using IoTSharp.Data;

namespace IoTSharp.FlowRuleEngine;

/// <summary>运行权限来自部署配置。节点的可编辑属性、角色和规则缓存均不能自行授予宿主权限。</summary>
internal static class RuleScriptPolicy
{
    internal const string Denied = "该脚本节点尚未获准在宿主运行。";

    /// <summary>普通节点、内置执行器、仅处理 JSON 的 SQL 和受限 Jint 不需要宿主权限。</summary>
    internal static bool RequiresApproval(string engine) =>
        !string.IsNullOrEmpty(engine) && engine is not ("executor" or "javascript" or "sql");

    /// <summary>每次分发都核对节点、语言和实际源码。复制、重建节点或改动源码均需重新审批。</summary>
    internal static bool CanExecute(AppSettings settings, Flow node)
    {
        var engine = node.NodeProcessScriptType;
        if (!RequiresApproval(engine)) return true;
        if (engine is not ("csharp" or "python" or "lua") || node.FlowId == Guid.Empty
            || string.IsNullOrWhiteSpace(node.NodeProcessScript) || settings.ApprovedRuleScripts == null
            || !settings.ApprovedRuleScripts.TryGetValue(node.FlowId, out var approval)) return false;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.NodeProcessScript)));
        return string.Equals(approval, $"{engine}:{digest}", StringComparison.OrdinalIgnoreCase);
    }
}
