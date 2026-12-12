using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using IoTSharp.Contracts.Semantic;

namespace IoTSharp.Contracts;

/// <summary>
/// 健康观测来源的类型。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<HealthObservationSourceType>))]
public enum HealthObservationSourceType
{
    Device,
    Gateway,
    EdgeNode,
    External
}

/// <summary>
/// 查询时点上的观测新鲜度。
/// </summary>
public enum HealthObservationFreshness
{
    Unknown,
    Fresh,
    Stale
}

/// <summary>
/// 标识生成观测的设备、运行时或外部系统。
/// </summary>
public sealed record HealthObservationSourceDto
{
    /// <summary>生成观测的来源类型。</summary>
    public required HealthObservationSourceType Type { get; init; }

    /// <summary>平台来源使用相应对象的 GUID。外部来源使用带系统命名空间的稳定标识。</summary>
    public required string Id { get; init; }

    /// <summary>生成观测的采集器实例标识，按需提供。</summary>
    public string? InstanceId { get; init; }
}

/// <summary>
/// 设备健康观测 v1，引用 semantic-core 点位并保留观测来源。
/// </summary>
public sealed record HealthObservationDto
{
    /// <summary>健康观测 v1 合同版本。</summary>
    public const string Version = "health-observation-v1";

    /// <summary>线上载荷声明的合同版本。</summary>
    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    /// <summary>供重复上报与历史查询关联的稳定观测标识。</summary>
    public required string ObservationId { get; init; }

    /// <summary>被观测的 Device 实例标识。</summary>
    public required Guid DeviceId { get; init; }

    /// <summary>semantic-core 中描述观测含义的点位标识。</summary>
    public required string SemanticId { get; init; }

    /// <summary>同一 Device 中被观测的外设或部件标识。</summary>
    public string? ComponentKey { get; init; }

    /// <summary>采集或生成观测的来源。</summary>
    public required HealthObservationSourceDto Source { get; init; }

    /// <summary>来源实际采样的时间。缺少源时间时留空。</summary>
    public DateTimeOffset? ObservedAt { get; init; }

    /// <summary>接收端记录到这条观测的时间。</summary>
    public required DateTimeOffset ReceivedAt { get; init; }

    /// <summary>按采样策略确定的失效时点，须晚于已知采样时间。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>semantic-core 归一化值，形状由引用点位的数据类型决定。</summary>
    public JsonElement? Value { get; init; }

    /// <summary>需要追溯时携带的来源原值。</summary>
    public JsonElement? RawValue { get; init; }

    /// <summary>semantic-core 单位代码，例如 Cel。</summary>
    public string? Unit { get; init; }

    /// <summary>本次采样质量。质量尚未报告时为 Unknown。</summary>
    public QualityStatus Quality { get; init; } = QualityStatus.Unknown;

    /// <summary>采集端提供的状态或质量代码。</summary>
    public string? StatusCode { get; init; }

    /// <summary>将来源值映射到语义点位的版本。历史数据缺少该信息时留空。</summary>
    public string? MappingVersion { get; init; }

    /// <summary>
    /// 按指定查询时点和观测有效期判定新鲜度。
    /// </summary>
    /// <param name="asOf">用于判定新鲜度的查询时点。</param>
    /// <returns>证据不足时为 Unknown。达到失效时点时为 Stale。</returns>
    public HealthObservationFreshness GetFreshness(DateTimeOffset asOf)
    {
        if (ObservedAt is not { } observedAt || ExpiresAt is not { } expiresAt
            || asOf < ReceivedAt || asOf < observedAt)
        {
            return HealthObservationFreshness.Unknown;
        }

        return asOf < expiresAt ? HealthObservationFreshness.Fresh : HealthObservationFreshness.Stale;
    }
}

/// <summary>
/// 校验健康观测 v1 的载荷结构和时间关系。
/// </summary>
public static class HealthObservationContractValidation
{
    private const int MaxTextLength = 256;

    /// <summary>单个 JSON 值允许的最大字符数。</summary>
    public const int MaxJsonValueLength = 4096;

    /// <summary>检查观测的标识、来源、时间及 JSON 值。</summary>
    /// <param name="observation">待校验的观测。</param>
    /// <param name="error">校验失败时的原因。</param>
    /// <returns>观测符合 v1 合同约束时返回 true。</returns>
    public static bool TryValidate(HealthObservationDto? observation, out string error)
    {
        if (observation is null || observation.ContractVersion != HealthObservationDto.Version)
        {
            error = $"payload must use {HealthObservationDto.Version}";
            return false;
        }

        if (!ValidateText(observation.ObservationId, "observationId", true, out error)
            || !ValidateText(observation.SemanticId, "semanticId", true, out error)
            || !ValidateText(observation.ComponentKey, "componentKey", false, out error)
            || !ValidateText(observation.Unit, "unit", false, out error)
            || !ValidateText(observation.StatusCode, "statusCode", false, out error)
            || !ValidateText(observation.MappingVersion, "mappingVersion", false, out error))
        {
            return false;
        }

        if (observation.DeviceId == Guid.Empty)
        {
            error = "deviceId must be a non-empty UUID";
            return false;
        }

        if (observation.Source is not { } source || !Enum.IsDefined(source.Type))
        {
            error = "source.type is required and must be defined";
            return false;
        }

        if (!ValidateText(source.Id, "source.id", true, out error)
            || !ValidateText(source.InstanceId, "source.instanceId", false, out error))
        {
            return false;
        }

        if (source.Type != HealthObservationSourceType.External
            && (!Guid.TryParseExact(source.Id, "D", out var sourceId) || sourceId == Guid.Empty))
        {
            error = "source.id must be a non-empty UUID for platform sources";
            return false;
        }

        if (source.Type == HealthObservationSourceType.Device
            && Guid.TryParseExact(source.Id, "D", out var deviceSourceId)
            && deviceSourceId != observation.DeviceId)
        {
            error = "source.id must match deviceId when source.type is Device";
            return false;
        }

        if (observation.ReceivedAt == default || observation.ObservedAt == default(DateTimeOffset))
        {
            error = "receivedAt is required and observedAt must be a valid timestamp when supplied";
            return false;
        }

        if (observation.ExpiresAt is { } expiresAt
            && (observation.ObservedAt is not { } observedAt || expiresAt <= observedAt))
        {
            error = "expiresAt requires observedAt and must be later than observedAt";
            return false;
        }

        if (!Enum.IsDefined(observation.Quality))
        {
            error = "quality is invalid";
            return false;
        }

        return ValidateValue(observation.Value, "value", out error)
            && ValidateValue(observation.RawValue, "rawValue", out error);
    }

    private static bool ValidateText(string? value, string field, bool required, out string error)
    {
        if ((required || value is not null) && (string.IsNullOrWhiteSpace(value) || value.Length > MaxTextLength))
        {
            error = $"{field} must contain non-whitespace text and be at most {MaxTextLength} characters";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidateValue(JsonElement? value, string field, out string error)
    {
        if (value is { } element
            && (element.ValueKind == JsonValueKind.Undefined || element.GetRawText().Length > MaxJsonValueLength))
        {
            error = $"{field} must be valid JSON with at most {MaxJsonValueLength} characters";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>
/// 健康观测历史的有界归一化策略，用于处理乱序回执和重复重放。
/// </summary>
public static class HealthObservationHistoryPolicy
{
    /// <summary>
    /// 按接收时间倒序返回有效观测，并按稳定观测标识去重。
    /// </summary>
    /// <param name="observations">待归一化的观测序列。</param>
    /// <param name="limit">最多返回的记录数，范围为 1 到 100。</param>
    /// <returns>去重、排序并截断后的观测。</returns>
    public static IReadOnlyList<HealthObservationDto> Normalize(
        IEnumerable<HealthObservationDto> observations,
        int limit = 100)
    {
        ArgumentNullException.ThrowIfNull(observations);
        limit = Math.Clamp(limit, 1, 100);

        return observations
            .Where(observation => HealthObservationContractValidation.TryValidate(observation, out _))
            .GroupBy(observation => observation.ObservationId, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(observation => observation.ReceivedAt)
                .ThenByDescending(observation => observation.ObservationId, StringComparer.Ordinal)
                .First())
            .OrderByDescending(observation => observation.ReceivedAt)
            .ThenByDescending(observation => observation.ObservationId, StringComparer.Ordinal)
            .Take(limit)
            .ToArray();
    }
}
