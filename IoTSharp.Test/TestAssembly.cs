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

[CollectionDefinition(IntegrationTestCollectionNames.ProviderMatrixApplication, DisableParallelization = true)]
public sealed class ProviderMatrixApplicationCollection : ICollectionFixture<AppFixture>
{
}
