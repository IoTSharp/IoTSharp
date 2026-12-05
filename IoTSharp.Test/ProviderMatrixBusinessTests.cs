#nullable enable

using Xunit;

namespace IoTSharp.Test;

/// <summary>
/// 通用 provider 业务套件。IOTSHARP_TEST_PROFILE 决定实际中间件组合。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class ProviderMatrixBusinessTests
    : IoTSharpBusinessTestSuite<AppFixture>
{
    public ProviderMatrixBusinessTests(AppFixture fixture)
        : base(fixture)
    {
    }
}
