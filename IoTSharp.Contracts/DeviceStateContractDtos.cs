using System;
using System.Text.Json.Serialization;
using IoTSharp.Contracts.Semantic;

namespace IoTSharp.Contracts;

/// <summary>
/// 设备连接证据的归一化状态。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceConnectionState>))]
public enum DeviceConnectionState
{
    Unknown,
    Connected,
    Disconnected
}

/// <summary>
/// 设备最近活动证据的归一化状态。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceActivityState>))]
public enum DeviceActivityState
{
    Unknown,
    Active,
    Inactive
}

/// <summary>
/// 设备数据新鲜度。没有源时间和过期策略时必须保持 Unknown。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceDataFreshness>))]
public enum DeviceDataFreshness
{
    Unknown,
    Fresh,
    Stale
}

/// <summary>
/// 设备功能状态。平台没有可靠功能证据时必须保持 Unknown。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceFunctionalState>))]
public enum DeviceFunctionalState
{
    Unknown,
    Healthy,
    Degraded,
    Fault,
    Maintenance
}

/// <summary>
/// 设备业务状态 v1，分别表达连接、活动、数据新鲜度和功能状态。
/// </summary>
public sealed record DeviceStateDto
{
    /// <summary>设备状态合同版本。</summary>
    public const string Version = "device-state-v1";

    /// <summary>线上载荷声明的合同版本。</summary>
    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    /// <summary>设备实例标识。</summary>
    public required Guid DeviceId { get; init; }

    /// <summary>设备绑定的 Product 标识。</summary>
    public Guid? ProductId { get; init; }

    /// <summary>设备绑定的 Asset 标识。</summary>
    public Guid? AssetId { get; init; }

    /// <summary>连接状态。</summary>
    public DeviceConnectionState ConnectionState { get; init; }

    /// <summary>活动状态。</summary>
    public DeviceActivityState ActivityState { get; init; }

    /// <summary>数据新鲜度。</summary>
    public DeviceDataFreshness DataFreshness { get; init; }

    /// <summary>功能状态。</summary>
    public DeviceFunctionalState FunctionalState { get; init; }

    /// <summary>根据当前在线判定规则得到的在线结果。</summary>
    public bool? Online { get; init; }

    /// <summary>在线结果的判定依据。</summary>
    public DeviceOnlineReason OnlineReason { get; init; }

    /// <summary>状态来源的有效观测时间。</summary>
    public DateTimeOffset? ObservedAt { get; init; }

    /// <summary>平台接收状态观测的时间。</summary>
    public DateTimeOffset? ReceivedAt { get; init; }

    /// <summary>状态失效时间。缺少过期策略时留空。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>状态或质量代码。</summary>
    public string? StatusCode { get; init; }

    /// <summary>状态质量。</summary>
    public QualityStatus Quality { get; init; } = QualityStatus.Unknown;
}

/// <summary>
/// 校验设备状态 v1 的结构和时间关系。
/// </summary>
public static class DeviceStateContractValidation
{
    private const int MaxStatusCodeLength = 256;

    /// <summary>验证设备状态合同。</summary>
    /// <param name="state">待验证的设备状态。</param>
    /// <param name="error">失败原因。</param>
    /// <returns>合同有效时返回 true。</returns>
    public static bool TryValidate(DeviceStateDto? state, out string error)
    {
        if (state is null || state.ContractVersion != DeviceStateDto.Version)
        {
            error = $"payload must use {DeviceStateDto.Version}";
            return false;
        }

        if (state.DeviceId == Guid.Empty)
        {
            error = "deviceId must be a non-empty UUID";
            return false;
        }

        if (!Enum.IsDefined(state.ConnectionState)
            || !Enum.IsDefined(state.ActivityState)
            || !Enum.IsDefined(state.DataFreshness)
            || !Enum.IsDefined(state.FunctionalState)
            || !Enum.IsDefined(state.OnlineReason)
            || !Enum.IsDefined(state.Quality))
        {
            error = "state contains an invalid enum value";
            return false;
        }

        if (state.StatusCode is { Length: > MaxStatusCodeLength })
        {
            error = $"statusCode must be at most {MaxStatusCodeLength} characters";
            return false;
        }

        if (state.ExpiresAt is { } expiresAt
            && (state.ObservedAt is not { } observedAt || expiresAt <= observedAt))
        {
            error = "expiresAt requires observedAt and must be later than observedAt";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
