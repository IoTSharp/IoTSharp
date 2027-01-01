#nullable enable

using System;
using System.Text.Json;
using IoTSharp.Contracts;
using IoTSharp.Contracts.Semantic;
using Xunit;

namespace IoTSharp.Test.Contracts;

/// <summary>验证设备业务状态 v1 的独立状态语义和时间边界。</summary>
public sealed class DeviceStateContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void State_RoundTripsSeparateConnectionActivityAndUnknownBoundaries()
    {
        var state = new DeviceStateDto
        {
            DeviceId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ProductId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            AssetId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            ConnectionState = DeviceConnectionState.Connected,
            ActivityState = DeviceActivityState.Active,
            DataFreshness = DeviceDataFreshness.Unknown,
            FunctionalState = DeviceFunctionalState.Unknown,
            Online = true,
            OnlineReason = DeviceOnlineReason.PersistentConnection,
            ReceivedAt = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero),
            Quality = QualityStatus.Unknown
        };

        Assert.True(DeviceStateContractValidation.TryValidate(state, out var error), error);

        var json = JsonSerializer.Serialize(state, JsonOptions);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(DeviceStateDto.Version, document.RootElement.GetProperty("contractVersion").GetString());
        Assert.Equal("Connected", document.RootElement.GetProperty("connectionState").GetString());
        Assert.Equal("Active", document.RootElement.GetProperty("activityState").GetString());
        Assert.Equal("Unknown", document.RootElement.GetProperty("dataFreshness").GetString());
        Assert.Equal("Unknown", document.RootElement.GetProperty("functionalState").GetString());
        Assert.Equal("unknown", document.RootElement.GetProperty("quality").GetString());
    }

    [Fact]
    public void Validation_RejectsExpiryWithoutObservedTime()
    {
        var state = new DeviceStateDto
        {
            DeviceId = Guid.NewGuid(),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };

        Assert.False(DeviceStateContractValidation.TryValidate(state, out var error));
        Assert.Contains("observedAt", error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_RejectsInvalidDeviceIdentity()
    {
        var state = new DeviceStateDto
        {
            DeviceId = Guid.Empty
        };

        Assert.False(DeviceStateContractValidation.TryValidate(state, out var error));
        Assert.Contains("deviceId", error, StringComparison.Ordinal);
    }
}
