using IoTSharp.Extensions;
using System.Text.Json;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>验证普通属性与连接凭据的默认暴露边界。</summary>
public sealed class AttributeExposurePolicyTests
{
    [Theory]
    [InlineData("temperature", false)]
    [InlineData("areaNo", false)]
    [InlineData("mqtt_password", true)]
    [InlineData("access-token", true)]
    [InlineData("clientCertificatePem", true)]
    [InlineData("connection_string", true)]
    [InlineData("username", true)]
    [InlineData("device_pwd", true)]
    public void IsSensitiveKey_UsesNormalizedCredentialFragments(string keyName, bool expected)
    {
        Assert.Equal(expected, AttributeExposurePolicy.IsSensitiveKey(keyName));
    }

    [Fact]
    public void FilterValues_PreservesOrdinaryValuesAndRemovesSensitiveValues()
    {
        var values = AttributeExposurePolicy.FilterValues(
        [
            new("temperature", (object)23.5),
            new("device_password", (object)"secret")
        ]);

        var ordinary = Assert.Single(values);
        Assert.Equal("temperature", ordinary.Key);
        Assert.Equal(23.5, ordinary.Value);
    }

    [Fact]
    public void FilterValue_RemovesNestedJsonCredentials()
    {
        var value = AttributeExposurePolicy.FilterValue(
            "connection",
            "{\"host\":\"broker.example\",\"username\":\"operator\",\"auth\":{\"password\":\"secret\"},\"channels\":[{\"token\":\"hidden\",\"name\":\"telemetry\"}]}" );

        Assert.Equal(
            "{\"host\":\"broker.example\",\"channels\":[{\"name\":\"telemetry\"}]}",
            value);
    }

    [Fact]
    public void FilterValue_RemovesNestedXmlCredentials()
    {
        var value = AttributeExposurePolicy.FilterValue(
            "connection",
            "<connection username=\"operator\" endpoint=\"broker.example\"><password>secret</password><channel token=\"hidden\" name=\"telemetry\" /></connection>");

        Assert.Equal(
            "<connection endpoint=\"broker.example\"><channel name=\"telemetry\" /></connection>",
            value);
    }

    [Fact]
    public void FilterValue_RemovesNestedJsonElementCredentials()
    {
        using var document = JsonDocument.Parse(
            "{\"host\":\"broker.example\",\"token\":\"hidden\",\"tls\":{\"certificate\":\"private\",\"enabled\":true}}" );

        var value = Assert.IsType<JsonElement>(
            AttributeExposurePolicy.FilterValue("connection", document.RootElement));

        Assert.Equal("broker.example", value.GetProperty("host").GetString());
        Assert.False(value.TryGetProperty("token", out _));
        Assert.False(value.GetProperty("tls").TryGetProperty("certificate", out _));
        Assert.True(value.GetProperty("tls").GetProperty("enabled").GetBoolean());
    }
}
