#nullable enable

using IoTSharp.Test;

using Xunit;

namespace IoTSharp.Test.Integration.ProviderMatrix;

/// <summary>
/// 通用 provider 业务套件。IOTSHARP_TEST_PROFILE 决定实际中间件组合。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class ProviderMatrixBusinessTests
    : IoTSharpBusinessTestSuite<AppFixture>
{
    /// <summary>验证 ProviderMatrixBusinessTests 对应的测试场景。</summary>
    public ProviderMatrixBusinessTests(AppFixture fixture)
        : base(fixture)
    {
    }
}
