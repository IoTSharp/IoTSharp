using System;
using System.Collections.Generic;

namespace IoTSharp.Data;

/// <summary>
/// 资产父子层级的确定性校验规则。
/// </summary>
public static class AssetHierarchyPolicy
{
    /// <summary>
    /// 防止异常数据导致层级校验无限遍历。
    /// </summary>
    public const int MaxDepth = 256;

    /// <summary>
    /// 校验资产的父节点不会形成自引用或环。
    /// </summary>
    /// <param name="assetId">正在创建或修改的资产标识。新建资产可以传空 Guid。</param>
    /// <param name="parentAssetId">候选父资产标识。</param>
    /// <param name="parentByAssetId">当前租户和客户下的资产父节点关系。</param>
    /// <param name="error">失败原因。</param>
    /// <returns>层级有效时返回 true。</returns>
    public static bool TryValidateParent(
        Guid assetId,
        Guid? parentAssetId,
        IReadOnlyDictionary<Guid, Guid?> parentByAssetId,
        out string error)
    {
        if (!parentAssetId.HasValue)
        {
            error = string.Empty;
            return true;
        }

        if (parentAssetId.Value == Guid.Empty || parentAssetId.Value == assetId)
        {
            error = "parentAssetId must identify a different existing asset";
            return false;
        }

        var visited = new HashSet<Guid>();
        var current = parentAssetId;
        for (var depth = 0; depth < MaxDepth && current.HasValue; depth++)
        {
            if (!visited.Add(current.Value))
            {
                error = "asset hierarchy contains a cycle";
                return false;
            }

            if (current.Value == assetId)
            {
                error = "parentAssetId must not be a descendant of the current asset";
                return false;
            }

            if (!parentByAssetId.TryGetValue(current.Value, out current))
            {
                break;
            }
        }

        if (current.HasValue)
        {
            error = "asset hierarchy exceeds the supported depth";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
