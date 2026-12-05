using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace IoTSharp.Test;

/// <summary>
/// 集成测试共享宿主的集合名称。
/// </summary>
public static class IntegrationTestCollectionNames
{
    public const string ProviderMatrixApplication = "ProviderMatrixApplication";
}

/// <summary>集中验证 ProviderMatrixApplicationCollection 相关的测试行为。</summary>
[CollectionDefinition(IntegrationTestCollectionNames.ProviderMatrixApplication, DisableParallelization = true)]
public sealed class ProviderMatrixApplicationCollection : ICollectionFixture<AppFixture>
{
}
