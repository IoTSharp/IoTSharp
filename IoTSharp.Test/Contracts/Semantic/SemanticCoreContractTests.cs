#nullable enable

using IoTSharp.Test;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IoTSharp.Contracts.Semantic;
using Xunit;

namespace IoTSharp.Test.Contracts.Semantic;

/// <summary>集中验证 SemanticCoreContractTests 相关的测试行为。</summary>
public sealed class SemanticCoreContractTests
{
    /// <summary>验证 SemanticCoreArtifacts_ExistAndAreParseable 对应的测试场景。</summary>
    [Fact]
    public void SemanticCoreArtifacts_ExistAndAreParseable()
    {
        var contractsPath = Path.Combine(FindRepositoryRoot(), "IoTSharp.Contracts");
        var files = new[]
        {
            "semantic-core.v1.schema.json",
            Path.Combine("docs", "semantic-core-opcua-binding-v1.md"),
            Path.Combine("examples", "semantic-core.v1.sample.json"),
            Path.Combine("examples", "semantic-core.modbus-bindings.v1.sample.json"),
            Path.Combine("examples", "semantic-core.mqtt-uns-bindings.v1.sample.json"),
            Path.Combine("examples", "semantic-core.opcua-bindings.v1.sample.json"),
            Path.Combine("examples", "semantic-core.protocol-bindings.v1.sample.json")
        };

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var file in files)
        {
            var path = Path.Combine(contractsPath, file);
            Assert.True(File.Exists(path), $"Missing semantic-core artifact: {file}");

            // 根据当前测试条件选择对应的验证路径。
            if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
            }
        }

        var schema = File.ReadAllText(Path.Combine(contractsPath, "semantic-core.v1.schema.json"));
        Assert.Contains("\"$id\": \"https://iotsharp.net/schemas/semantic-core.v1.schema.json\"", schema);
        Assert.Contains("\"modbusTcp\"", schema);
        Assert.Contains("\"modbusRtu\"", schema);
        Assert.Contains("\"opcUa\"", schema);
        Assert.Contains("\"mqtt\"", schema);
    }

    /// <summary>验证 SemanticCoreSamples_ValidateWithoutErrors 对应的测试场景。</summary>
    [Theory]
    [MemberData(nameof(ValidSemanticCoreSamples))]
    public void SemanticCoreSamples_ValidateWithoutErrors(string fileName)
    {
        var path = Path.Combine(FindRepositoryRoot(), "IoTSharp.Contracts", "examples", fileName);
        var json = File.ReadAllText(path);
        var model = JsonSerializer.Deserialize<SemanticModel>(json, SemanticCoreJson.CreateOptions());

        Assert.NotNull(model);
        Assert.Equal(SemanticCoreJson.SchemaVersion, model!.SchemaVersion);

        var diagnostics = SemanticModelValidator.Validate(model);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == SemanticValidationSeverity.Error);
    }

    /// <summary>验证 SemanticCoreInvalidSamples_AreRejected 对应的测试场景。</summary>
    [Theory]
    [MemberData(nameof(InvalidSemanticCoreSamples))]
    public void SemanticCoreInvalidSamples_AreRejected(string fileName)
    {
        var path = Path.Combine(FindRepositoryRoot(), "IoTSharp.Contracts", "examples", "invalid", fileName);
        var json = File.ReadAllText(path);

        try
        {
            var model = JsonSerializer.Deserialize<SemanticModel>(json, SemanticCoreJson.CreateOptions());
            var diagnostics = SemanticModelValidator.Validate(model);
            Assert.Contains(diagnostics, diagnostic => diagnostic.Severity == SemanticValidationSeverity.Error);
        }
        // 捕获预期异常，继续完成当前测试的清理和断言。
        catch (JsonException)
        {
            Assert.True(true);
        }
    }

    /// <summary>验证 ValidSemanticCoreSamples 对应的测试场景。</summary>
    public static IEnumerable<object[]> ValidSemanticCoreSamples()
    {
        yield return ["semantic-core.v1.sample.json"];
        yield return ["semantic-core.modbus-bindings.v1.sample.json"];
        yield return ["semantic-core.mqtt-uns-bindings.v1.sample.json"];
        yield return ["semantic-core.opcua-bindings.v1.sample.json"];
        yield return ["semantic-core.protocol-bindings.v1.sample.json"];
    }

    /// <summary>验证 InvalidSemanticCoreSamples 对应的测试场景。</summary>
    public static IEnumerable<object[]> InvalidSemanticCoreSamples()
    {
        yield return ["semantic-core.asset-parent-cycle.invalid.json"];
        yield return ["semantic-core.external-reference-state.invalid.json"];
        yield return ["semantic-core.invalid-access.invalid.json"];
        yield return ["semantic-core.invalid-asset-path.invalid.json"];
        yield return ["semantic-core.missing-source.invalid.json"];
        yield return ["semantic-core.missing-unit.invalid.json"];
        yield return ["semantic-core.orphan-point.invalid.json"];
        yield return ["semantic-core.protocol-binding-missing-address.invalid.json"];
        yield return ["semantic-core.protocol-binding-secret.invalid.json"];
        yield return ["semantic-core.protocol-binding-unused.invalid.json"];
    }

    /// <summary>封装 FindRepositoryRoot 使用的测试辅助逻辑。</summary>
    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        while (directory != null)
        {
            var contractsProject = Path.Combine(directory.FullName, "IoTSharp.Contracts", "IoTSharp.Contracts.csproj");
            // 根据当前测试条件选择对应的验证路径。
            if (File.Exists(contractsProject))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Cannot locate IoTSharp repository root from test output path.");
    }
}
