using System;
using System.Collections.Generic;
using IoTSharp.Data;
using Xunit;

namespace IoTSharp.Test.Devices.Health;

/// <summary>验证 O1 资产父子层级的环检测规则。</summary>
public sealed class AssetHierarchyPolicyTests
{
    [Fact]
    public void RootAsset_DoesNotRequireParent()
    {
        var valid = AssetHierarchyPolicy.TryValidateParent(
            Guid.NewGuid(),
            null,
            new Dictionary<Guid, Guid?>(),
            out var error);

        Assert.True(valid, error);
    }

    [Fact]
    public void ParentCannotBeCurrentAssetOrDescendant()
    {
        var root = Guid.NewGuid();
        var child = Guid.NewGuid();
        var parents = new Dictionary<Guid, Guid?>
        {
            [root] = null,
            [child] = root
        };

        Assert.False(AssetHierarchyPolicy.TryValidateParent(root, root, parents, out var selfError));
        Assert.Contains("different", selfError, StringComparison.Ordinal);

        Assert.False(AssetHierarchyPolicy.TryValidateParent(root, child, parents, out var cycleError));
        Assert.Contains("descendant", cycleError, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingCycleIsRejected()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var parents = new Dictionary<Guid, Guid?>
        {
            [first] = second,
            [second] = first
        };

        Assert.False(AssetHierarchyPolicy.TryValidateParent(Guid.NewGuid(), first, parents, out var error));
        Assert.Contains("cycle", error, StringComparison.Ordinal);
    }
}
