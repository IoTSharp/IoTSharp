using System;
using InfluxDB.Client.Writes;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Security;

/// <summary>验证 InfluxDB line protocol 边界输入不会进入遥测写入路径。</summary>
public sealed class InfluxDbLineProtocolSafetyTests
{
    [Theory]
    [InlineData("")]
    [InlineData("pressure\\")]
    [InlineData("pressure\\suffix")]
    [InlineData("pressure\rvalue")]
    [InlineData("pressure\nvalue")]
    public void FieldNamesWithUnsupportedLineProtocolCharactersAreRejected(string fieldName)
    {
        var telemetry = new TelemetryData
        {
            KeyName = fieldName,
            Type = DataType.Double,
            Value_Double = 1.0
        };

        Assert.False(InfluxDBStorage.IsSafeLineProtocolField(telemetry));
    }

    [Theory]
    [InlineData("pressure value")]
    [InlineData("pressure=value")]
    [InlineData("pressure")]
    public void CompatibleFieldNamesRemainAllowed(string fieldName)
    {
        var telemetry = new TelemetryData
        {
            KeyName = fieldName,
            Type = DataType.Double,
            Value_Double = 1.0
        };

        Assert.True(InfluxDBStorage.IsSafeLineProtocolField(telemetry));
    }

    [Fact]
    public void TextualValuesWithActualLineBreaksAreRejected()
    {
        var values = new[]
        {
            new TelemetryData { KeyName = "text", Type = DataType.String, Value_String = "line\nbreak" },
            new TelemetryData { KeyName = "json", Type = DataType.Json, Value_Json = "{\"message\":\"line\rbreak\"}" },
            new TelemetryData { KeyName = "xml", Type = DataType.XML, Value_XML = "<value>line\nbreak</value>" }
        };

        Assert.All(values, telemetry => Assert.False(InfluxDBStorage.IsSafeLineProtocolField(telemetry)));
    }

    [Fact]
    public void TextualValuesWithEscapedNewlineSequencesRemainAllowed()
    {
        var telemetry = new TelemetryData
        {
            KeyName = "json",
            Type = DataType.Json,
            Value_Json = "{\"message\":\"line\\nbreak\"}"
        };

        Assert.True(InfluxDBStorage.IsSafeLineProtocolField(telemetry));
    }

    [Fact]
    public void PointDataStillEscapesCompatibleFieldNames()
    {
        var protocol = PointData.Measurement("TelemetryData")
            .Tag("DeviceId", Guid.Empty.ToString())
            .Field("pressure value", 1.0)
            .ToLineProtocol();

        Assert.Contains("pressure\\ value=1", protocol, StringComparison.Ordinal);
    }
}
