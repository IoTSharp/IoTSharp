using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Services;
using Xunit;

namespace IoTSharp.Test.Collection;

/// <summary>验证采集模板可以生成至少一个实际运行时采集任务。</summary>
public sealed class CollectionTemplateValidationTests
{
    [Fact]
    public void Validate_RejectsTemplateWithNoEnabledPoints()
    {
        var template = CreateTemplate(enabled: false);

        var result = CollectionTemplateService.Validate(template);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == "point.enabled.required");
    }

    [Fact]
    public void Validate_AllowsTemplateWithAnEnabledPoint()
    {
        var template = CreateTemplate(enabled: true);

        var result = CollectionTemplateService.Validate(template);

        Assert.True(result.Success);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == CollectionTemplateDiagnosticSeverity.Error);
    }

    private static CollectionTemplate CreateTemplate(bool enabled)
    {
        var template = new CollectionTemplate
        {
            TemplateKey = "lane-health",
            Name = "Lane health",
            SemanticModelId = "semantic-core-v1",
            Protocol = new CollectionProtocolTemplate
            {
                Protocol = CollectionProtocolType.Modbus,
                ProtocolKind = "modbusTcp"
            }
        };
        template.Connections.Add(new CollectionConnectionTemplate
        {
            ConnectionKey = "lane-controller",
            ConnectionName = "Lane controller",
            Transport = "Tcp",
            Host = "127.0.0.1",
            Port = 502,
            TimeoutMs = 3000,
            RetryCount = 2
        });
        template.Points.Add(new CollectionPointTemplate
        {
            ConnectionKey = "lane-controller",
            PointKey = "lane-temperature",
            SemanticId = "iotsharp.lane.temperature",
            BindingId = "modbus:holding-register:40001",
            Name = "Lane temperature",
            Address = "40001",
            Length = 1,
            Enabled = enabled,
            SamplingPolicy = new CollectionSamplingPolicy { ReadPeriodMs = 5000 },
            Mapping = new CollectionMappingPolicy { TargetName = "laneTemperature" }
        });
        return template;
    }
}
