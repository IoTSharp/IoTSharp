using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace IoTSharp.Contracts;

/// <summary>RuleMessage 的受控来源类型。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleOriginatorType>))]
public enum RuleOriginatorType
{
    Product,
    Device,
    Asset,
    Gateway,
    EdgeNode,
    CollectionTemplate
}

/// <summary>规则节点输出关系的核心语义。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleRelationKind>))]
public enum RuleRelationKind
{
    Success,
    Failure,
    Timeout,
    Error,
    Unmatched,
    Custom
}

/// <summary>一次规则链执行的生命周期状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleExecutionStatus>))]
public enum RuleExecutionStatus
{
    Running,
    Succeeded,
    Failed,
    TimedOut,
    Cancelled,
    Error
}

/// <summary>节点步骤的生命周期状态。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RuleStepStatus>))]
public enum RuleStepStatus
{
    Running,
    Succeeded,
    Failed,
    TimedOut,
    Cancelled,
    Error
}

/// <summary>规则消息的单一 primary originator。</summary>
public sealed record RuleMessageOriginator
{
    /// <summary>来源对象类型。</summary>
    public RuleOriginatorType Type { get; init; } = RuleOriginatorType.Device;

    /// <summary>来源对象的稳定平台标识。</summary>
    public Guid Id { get; init; }
}

/// <summary>规则消息的受控上下文。上下文用于筛选和回看，不改变 primary originator。</summary>
public sealed record RuleMessageContext
{
    public Guid? ProductId { get; init; }
    public Guid? AssetId { get; init; }
    public Guid? GatewayId { get; init; }
    public Guid? EdgeNodeId { get; init; }
    public Guid? CollectionTemplateId { get; init; }
}

/// <summary>RuleMessage v1。</summary>
public sealed record RuleMessage
{
    /// <summary>线上消息合同版本。</summary>
    public const string Version = "rule-message-v1";

    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    /// <summary>消息在租户内的稳定标识。</summary>
    public string MessageId { get; init; } = string.Empty;

    /// <summary>跨节点和执行记录关联的稳定 trace 标识。</summary>
    public string TraceId { get; init; } = string.Empty;

    /// <summary>消息所属租户。</summary>
    public Guid TenantId { get; init; }

    /// <summary>消息的唯一 primary originator。</summary>
    public RuleMessageOriginator PrimaryOriginator { get; init; } = new();

    /// <summary>兼容调用方使用的来源别名，不参与 JSON 序列化。</summary>
    [JsonIgnore]
    public RuleMessageOriginator Originator
    {
        get => PrimaryOriginator;
        init => PrimaryOriginator = value;
    }

    /// <summary>实时消息类型，例如 telemetry、attribute 或 health-observation。</summary>
    public string MessageType { get; init; } = string.Empty;

    /// <summary>消息业务载荷。</summary>
    public JsonElement Payload { get; init; }

    /// <summary>不改变业务载荷的附加元数据。</summary>
    public IReadOnlyDictionary<string, JsonElement> Metadata { get; init; }
        = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

    /// <summary>Product、Asset、Gateway、EdgeNode 和 Collection Template 的受控上下文。</summary>
    public RuleMessageContext Context { get; init; } = new();

    /// <summary>消息产生时间。</summary>
    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>平台接收时间。</summary>
    public DateTimeOffset ReceivedAt { get; init; }
}

/// <summary>RuleRelation v1。核心关系使用 Kind，自定义关系使用 Name。</summary>
public sealed record RuleRelation
{
    public const string Version = "rule-relation-v1";

    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    public RuleRelationKind Kind { get; init; } = RuleRelationKind.Success;

    /// <summary>自定义关系名。核心关系可以省略，序列化读取时仍保留显式名称。</summary>
    public string? Name { get; init; }

    public string? Description { get; init; }

    public static RuleRelation Success => Create(RuleRelationKind.Success);
    public static RuleRelation Failure => Create(RuleRelationKind.Failure);
    public static RuleRelation Timeout => Create(RuleRelationKind.Timeout);
    public static RuleRelation Error => Create(RuleRelationKind.Error);
    public static RuleRelation Unmatched => Create(RuleRelationKind.Unmatched);

    public static RuleRelation Create(RuleRelationKind kind, string? name = null)
        => new() { Kind = kind, Name = name };
}

/// <summary>节点输入或输出端口及其 JSON Schema。</summary>
public sealed record RuleNodePort
{
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public JsonElement Schema { get; init; }
}

/// <summary>节点执行的重试预算。</summary>
public sealed record RuleRetryPolicy
{
    /// <summary>包含首次执行在内的最大尝试次数。</summary>
    public int MaxAttempts { get; init; } = 1;

    /// <summary>兼容只表达重试次数的配置。有效尝试次数为两者中较大的值。</summary>
    [JsonIgnore]
    public int MaxRetries { get; init; }

    public int BackoffMilliseconds { get; init; }
}

/// <summary>RuleNodeManifest v1，描述节点能力及执行边界。</summary>
public sealed record RuleNodeManifest
{
    public const string Version = "rule-node-manifest-v1";

    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    public string NodeType { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string NodeVersion { get; init; } = "1.0.0";
    public string? Help { get; init; }
    public string? HelpUrl { get; init; }
    public IReadOnlyList<RuleNodePort> Inputs { get; init; } = Array.Empty<RuleNodePort>();
    public IReadOnlyList<RuleNodePort> Outputs { get; init; } = Array.Empty<RuleNodePort>();
    public JsonElement ConfigurationSchema { get; init; }
    public JsonElement DefaultConfiguration { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();
    public int TimeoutMs { get; init; } = 30_000;
    public RuleRetryPolicy Retry { get; init; } = new();
    public IReadOnlyList<string> SideEffects { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> SecretReferences { get; init; } = Array.Empty<string>();
}

/// <summary>受控节点 manifest 注册表。注册表只保存已通过合同验证的节点定义。</summary>
public sealed class RuleNodeManifestRegistry
{
    private const int MaxManifestCount = 512;
    private readonly object _gate = new();
    private readonly Dictionary<string, RuleNodeManifest> _manifests = new(StringComparer.Ordinal);

    /// <summary>注册或替换同一节点类型和版本的 manifest。</summary>
    public bool TryRegister(RuleNodeManifest? manifest, out string error)
    {
        if (!RuleChainContractValidation.TryValidate(manifest, out error))
            return false;

        var key = GetKey(manifest!);
        lock (_gate)
        {
            if (!_manifests.ContainsKey(key) && _manifests.Count >= MaxManifestCount)
            {
                error = $"manifest registry is limited to {MaxManifestCount} entries";
                return false;
            }

            _manifests[key] = manifest!;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>按节点类型和版本读取 manifest。</summary>
    public bool TryGet(string nodeType, string nodeVersion, out RuleNodeManifest manifest)
    {
        var key = string.Concat(nodeType, "@", nodeVersion);
        lock (_gate)
            return _manifests.TryGetValue(key, out manifest!);
    }

    /// <summary>返回当前注册表的稳定快照。</summary>
    public IReadOnlyList<RuleNodeManifest> Snapshot()
    {
        lock (_gate)
            return _manifests.Values.OrderBy(item => item.NodeType, StringComparer.Ordinal)
                .ThenBy(item => item.NodeVersion, StringComparer.Ordinal).ToArray();
    }

    private static string GetKey(RuleNodeManifest manifest)
        => string.Concat(manifest.NodeType, "@", manifest.NodeVersion);
}

/// <summary>规则执行错误。跨边界返回前应使用 RuleChainContractValidation.RedactError。</summary>
public sealed record RuleError
{
    public string Code { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string? StackTrace { get; init; }
    public IReadOnlyDictionary<string, string> Details { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>一次 RuleChain 执行及其步骤 trace。</summary>
public sealed record RuleExecution
{
    public const string Version = "rule-execution-v1";

    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    public string ExecutionId { get; init; } = string.Empty;
    public string TraceId { get; init; } = string.Empty;
    public Guid TenantId { get; init; }
    public string RuleChainId { get; init; } = string.Empty;
    public string RuleChainVersion { get; init; } = string.Empty;
    public string MessageId { get; init; } = string.Empty;
    public RuleExecutionStatus Status { get; init; } = RuleExecutionStatus.Running;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public IReadOnlyList<RuleStepTrace> Steps { get; init; } = Array.Empty<RuleStepTrace>();
    public RuleError? Error { get; init; }
}

/// <summary>RuleChain 节点的一次最小步骤 trace。</summary>
public sealed record RuleStepTrace
{
    public const string Version = "rule-step-trace-v1";

    [JsonRequired]
    public string ContractVersion { get; init; } = Version;

    public string StepId { get; init; } = string.Empty;
    public string ExecutionId { get; init; } = string.Empty;
    public string TraceId { get; init; } = string.Empty;
    public string NodeId { get; init; } = string.Empty;
    public string NodeType { get; init; } = string.Empty;
    public RuleStepStatus Status { get; init; } = RuleStepStatus.Running;
    public RuleRelation Relation { get; init; } = RuleRelation.Success;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public JsonElement? Input { get; init; }
    public JsonElement? Output { get; init; }
    public RuleError? Error { get; init; }
    public IReadOnlyList<string> SideEffects { get; init; } = Array.Empty<string>();
}

/// <summary>M6-A 合同验证和错误脱敏。</summary>
public static class RuleChainContractValidation
{
    private const int MaxIdLength = 256;
    private const int MaxMessageTypeLength = 128;
    private const int MaxMetadataEntries = 64;
    private const int MaxSchemaLength = 64 * 1024;
    private static readonly Regex SecretPattern = new(
        @"(?i)(password|passwd|token|secret|api[-_]?key)(\s*[=:]\s*)[^\s,;]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>RuleMessage 校验别名，便于适配器按领域名称调用。</summary>
    public static bool TryValidateMessage(RuleMessage? message, out string error)
        => TryValidate(message, out error);

    /// <summary>RuleExecution 校验别名，便于适配器按领域名称调用。</summary>
    public static bool TryValidateExecution(RuleExecution? execution, out string error)
        => TryValidate(execution, out error);

    public static bool TryValidate(RuleMessage? message, out string error)
    {
        if (message is null || message.ContractVersion != RuleMessage.Version)
        {
            error = $"payload must use {RuleMessage.Version}";
            return false;
        }

        if (!ValidateText(message.MessageId, "messageId", true, out error)
            || !ValidateText(message.TraceId, "traceId", true, out error)
            || !ValidateText(message.MessageType, "messageType", true, out error, MaxMessageTypeLength))
            return false;

        if (message.TenantId == Guid.Empty)
        {
            error = "tenantId must be a non-empty UUID";
            return false;
        }

        if (!ValidateOriginator(message.PrimaryOriginator, "primaryOriginator", out error)
            || !ValidateContext(message.Context, out error))
            return false;

        if (message.OccurredAt == default || message.ReceivedAt == default)
        {
            error = "occurredAt and receivedAt are required timestamps";
            return false;
        }

        if (message.ReceivedAt < message.OccurredAt)
        {
            error = "receivedAt must not be earlier than occurredAt";
            return false;
        }

        if (message.Payload.ValueKind is JsonValueKind.Undefined)
        {
            error = "payload is required and must be valid JSON";
            return false;
        }

        if (message.Metadata is null || message.Metadata.Count > MaxMetadataEntries
            || message.Metadata.Keys.Any(key => string.IsNullOrWhiteSpace(key) || key.Length > MaxIdLength))
        {
            error = $"metadata must contain at most {MaxMetadataEntries} named entries";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidate(RuleRelation? relation, out string error)
    {
        if (relation is null || relation.ContractVersion != RuleRelation.Version || !Enum.IsDefined(relation.Kind))
        {
            error = $"relation must use {RuleRelation.Version} and a defined kind";
            return false;
        }

        if (relation.Kind == RuleRelationKind.Custom && !ValidateText(relation.Name, "relation.name", true, out error))
            return false;

        if (relation.Name is { Length: > MaxIdLength })
        {
            error = $"relation.name must be at most {MaxIdLength} characters";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidate(RuleNodeManifest? manifest, out string error)
    {
        if (manifest is null || manifest.ContractVersion != RuleNodeManifest.Version)
        {
            error = $"manifest must use {RuleNodeManifest.Version}";
            return false;
        }

        if (!ValidateText(manifest.NodeType, "nodeType", true, out error)
            || !ValidateText(manifest.Category, "category", true, out error)
            || !ValidateText(manifest.DisplayName, "displayName", true, out error)
            || !ValidateText(manifest.NodeVersion, "nodeVersion", true, out error))
            return false;

        if (manifest.TimeoutMs is <= 0 or > 300_000)
        {
            error = "timeoutMs must be between 1 and 300000 milliseconds";
            return false;
        }

        if (manifest.Retry is null || manifest.Retry.MaxAttempts is < 1 or > 11
            || manifest.Retry.MaxRetries is < 0 or > 10
            || manifest.Retry.BackoffMilliseconds is < 0 or > 300_000)
        {
            error = "retry policy is outside the allowed execution budget";
            return false;
        }

        if (!ValidatePorts(manifest.Inputs, "inputs", out error)
            || !ValidatePorts(manifest.Outputs, "outputs", out error)
            || !ValidateJsonSchema(manifest.ConfigurationSchema, "configurationSchema", out error)
            || !ValidateJsonSchema(manifest.DefaultConfiguration, "defaultConfiguration", out error))
            return false;

        if (manifest.Permissions is null || manifest.SideEffects is null || manifest.SecretReferences is null)
        {
            error = "manifest lists must not be null";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidate(RuleExecution? execution, out string error)
    {
        if (execution is null || execution.ContractVersion != RuleExecution.Version)
        {
            error = $"execution must use {RuleExecution.Version}";
            return false;
        }

        if (!ValidateText(execution.ExecutionId, "executionId", true, out error)
            || !ValidateText(execution.TraceId, "traceId", true, out error)
            || !ValidateText(execution.RuleChainId, "ruleChainId", true, out error)
            || !ValidateText(execution.RuleChainVersion, "ruleChainVersion", true, out error)
            || !ValidateText(execution.MessageId, "messageId", true, out error))
            return false;

        if (execution.TenantId == Guid.Empty || !Enum.IsDefined(execution.Status))
        {
            error = "execution tenantId and status are required";
            return false;
        }

        if (execution.StartedAt == default || execution.CompletedAt is { } completed && completed < execution.StartedAt)
        {
            error = "execution timestamps are invalid";
            return false;
        }

        if (execution.Steps is null)
        {
            error = "execution steps must not be null";
            return false;
        }

        if (execution.Steps.Count == 0)
        {
            error = "execution must contain at least one step trace";
            return false;
        }

        var stepIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in execution.Steps)
        {
            if (!TryValidate(step, out error))
                return false;
            if (step.ExecutionId != execution.ExecutionId || step.TraceId != execution.TraceId)
            {
                error = "step trace must use the execution trace and execution id";
                return false;
            }
            if (!stepIds.Add(step.StepId))
            {
                error = "stepId must be unique within an execution";
                return false;
            }
        }

        if (execution.Error is not null && !TryValidate(execution.Error, out error))
            return false;

        error = string.Empty;
        return true;
    }

    public static bool TryValidate(RuleStepTrace? trace, out string error)
    {
        if (trace is null || trace.ContractVersion != RuleStepTrace.Version)
        {
            error = $"step trace must use {RuleStepTrace.Version}";
            return false;
        }

        if (!ValidateText(trace.StepId, "stepId", true, out error)
            || !ValidateText(trace.ExecutionId, "executionId", true, out error)
            || !ValidateText(trace.TraceId, "traceId", true, out error)
            || !ValidateText(trace.NodeId, "nodeId", true, out error)
            || !ValidateText(trace.NodeType, "nodeType", true, out error))
            return false;

        if (!Enum.IsDefined(trace.Status) || trace.StartedAt == default
            || trace.CompletedAt is { } completed && completed < trace.StartedAt
            || !TryValidate(trace.Relation, out error))
            return false;

        if (trace.Error is not null && !TryValidate(trace.Error, out error))
            return false;

        error = string.Empty;
        return true;
    }

    public static bool TryValidate(RuleError? errorValue, out string error)
    {
        if (errorValue is null)
        {
            error = "error is required";
            return false;
        }

        if (!ValidateText(errorValue.Code, "error.code", true, out error)
            || !ValidateText(errorValue.Message, "error.message", true, out error))
            return false;

        if (errorValue.StackTrace is { Length: > 32_768 })
        {
            error = "error.stackTrace is too long";
            return false;
        }

        error = string.Empty;
        return true;
    }

    /// <summary>移除常见凭据键的值，供 trace 和审计边界使用。</summary>
    public static RuleError RedactError(RuleError errorValue)
    {
        ArgumentNullException.ThrowIfNull(errorValue);
        var details = (errorValue.Details ?? new Dictionary<string, string>(StringComparer.Ordinal)).ToDictionary(
            pair => pair.Key,
            pair => IsSensitiveKey(pair.Key) ? "***" : RedactSensitiveText(pair.Value),
            StringComparer.Ordinal);
        return errorValue with
        {
            Message = RedactSensitiveText(errorValue.Message),
            StackTrace = errorValue.StackTrace is null ? null : RedactSensitiveText(errorValue.StackTrace),
            Details = details
        };
    }

    /// <summary>对日志、trace 和审计中的常见键值形式做确定性脱敏。</summary>
    public static string RedactSensitiveText(string? text)
        => text is null ? string.Empty : SecretPattern.Replace(text, match => match.Groups[1].Value + match.Groups[2].Value + "***");

    private static bool IsSensitiveKey(string key)
        => SecretPattern.IsMatch(string.Concat(key, "=value"));

    private static bool ValidateOriginator(RuleMessageOriginator? originator, string field, out string error)
    {
        if (originator is null || !Enum.IsDefined(originator.Type) || originator.Id == Guid.Empty)
        {
            error = $"{field} requires a defined type and non-empty UUID";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidateContext(RuleMessageContext? context, out string error)
    {
        if (context is null)
        {
            error = "context must not be null";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidatePorts(IReadOnlyList<RuleNodePort>? ports, string field, out string error)
    {
        if (ports is null)
        {
            error = $"{field} must not be null";
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var port in ports)
        {
            if (port is null || !ValidateText(port.Name, $"{field}.name", true, out error)
                || !names.Add(port.Name))
            {
                error = $"{field} contains a missing or duplicate port name";
                return false;
            }
            if (!ValidateJsonSchema(port.Schema, $"{field}.{port.Name}.schema", out error))
                return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidateJsonSchema(JsonElement value, string field, out string error)
    {
        if (value.ValueKind is JsonValueKind.Undefined
            || value.GetRawText().Length > MaxSchemaLength)
        {
            error = $"{field} must be valid JSON and at most {MaxSchemaLength} characters";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidateText(string? value, string field, bool required, out string error, int maxLength = MaxIdLength)
    {
        if ((required || value is not null)
            && (string.IsNullOrWhiteSpace(value) || value.Length > maxLength))
        {
            error = $"{field} must contain non-whitespace text and be at most {maxLength} characters";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

/// <summary>把历史 BaseEvent/遥测载荷读取为 RuleMessage v1，不改变旧存储。</summary>
public static class RuleMessageCompatibility
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool TryRead(JsonElement input, out RuleMessage message, out string error)
    {
        var tenantId = ReadGuid(input, "tenantId");
        return TryRead(input, tenantId, out message, out error);
    }

    public static bool TryRead(JsonElement input, Guid tenantId, out RuleMessage message, out string error)
    {
        message = null!;
        if (input.ValueKind != JsonValueKind.Object)
        {
            error = "rule message input must be a JSON object";
            return false;
        }

        if (TryGetProperty(input, "contractVersion", out var version)
            && version.ValueKind == JsonValueKind.String
            && string.Equals(version.GetString(), RuleMessage.Version, StringComparison.Ordinal))
        {
            try
            {
                message = JsonSerializer.Deserialize<RuleMessage>(input.GetRawText(), JsonOptions)!;
            }
            catch (JsonException ex)
            {
                error = $"rule message JSON is invalid: {ex.Message}";
                return false;
            }

            if (RuleChainContractValidation.TryValidate(message, out error))
                return true;
            message = null!;
            return false;
        }

        var messageId = ReadText(input, "messageId") ?? ReadText(input, "eventId");
        var traceId = ReadText(input, "traceId") ?? ReadText(input, "bizid") ?? messageId;
        var messageType = ReadText(input, "messageType") ?? ReadText(input, "eventName") ?? "legacy";
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(traceId))
        {
            error = "legacy message requires eventId/messageId and bizid/traceId";
            return false;
        }

        var originator = ReadOriginator(input);
        if (originator is null)
        {
            error = "legacy message requires primaryOriginator/originator or deviceId";
            return false;
        }

        var payload = ReadJsonValue(input, "payload") ?? ReadJsonValue(input, "bizData");
        if (payload is null)
        {
            error = "legacy message requires payload or bizData";
            return false;
        }

        var occurredAt = ReadDate(input, "occurredAt") ?? ReadDate(input, "createrDateTime") ?? DateTimeOffset.UnixEpoch;
        var receivedAt = ReadDate(input, "receivedAt") ?? occurredAt;
        var metadata = ReadMetadata(input, "metadata") ?? ReadMetadata(input, "MataData")
            ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        message = new RuleMessage
        {
            ContractVersion = RuleMessage.Version,
            MessageId = messageId,
            TraceId = traceId,
            TenantId = tenantId,
            PrimaryOriginator = originator,
            MessageType = messageType,
            Payload = payload.Value,
            Metadata = metadata,
            OccurredAt = occurredAt,
            ReceivedAt = receivedAt
        };

        if (!RuleChainContractValidation.TryValidate(message, out error))
        {
            message = null!;
            return false;
        }

        return true;
    }

    private static RuleMessageOriginator? ReadOriginator(JsonElement input)
    {
        if (TryGetProperty(input, "primaryOriginator", out var primary)
            || TryGetProperty(input, "originator", out primary))
        {
            if (primary.ValueKind != JsonValueKind.Object)
                return null;
            var id = ReadGuid(primary, "id");
            var type = ReadOriginatorType(primary, "type");
            return id == Guid.Empty ? null : new RuleMessageOriginator { Id = id, Type = type };
        }

        var deviceId = ReadGuid(input, "deviceId");
        return deviceId == Guid.Empty ? null : new RuleMessageOriginator { Id = deviceId, Type = RuleOriginatorType.Device };
    }

    private static RuleOriginatorType ReadOriginatorType(JsonElement input, string name)
        => Enum.TryParse<RuleOriginatorType>(ReadText(input, name), true, out var type) ? type : RuleOriginatorType.Device;

    private static Dictionary<string, JsonElement>? ReadMetadata(JsonElement input, string name)
    {
        if (!TryGetProperty(input, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            try { value = JsonDocument.Parse(value.GetString()!).RootElement; }
            catch (JsonException) { return null; }
        }
        if (value.ValueKind != JsonValueKind.Object)
            return null;
        return value.EnumerateObject().ToDictionary(item => item.Name, item => item.Value.Clone(), StringComparer.Ordinal);
    }

    private static JsonElement? ReadJsonValue(JsonElement input, string name)
    {
        if (!TryGetProperty(input, name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            try { return JsonDocument.Parse(value.GetString()!).RootElement.Clone(); }
            catch (JsonException) { return JsonSerializer.SerializeToElement(value.GetString()); }
        }
        return value.Clone();
    }

    private static DateTimeOffset? ReadDate(JsonElement input, string name)
    {
        var text = ReadText(input, name);
        return DateTimeOffset.TryParse(text, out var result) ? result : null;
    }

    private static Guid ReadGuid(JsonElement input, string name)
    {
        var text = ReadText(input, name);
        return Guid.TryParse(text, out var result) ? result : Guid.Empty;
    }

    private static string? ReadText(JsonElement input, string name)
    {
        return TryGetProperty(input, name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Null => null,
                _ => value.ToString()
            }
            : null;
    }

    private static bool TryGetProperty(JsonElement input, string name, out JsonElement value)
    {
        foreach (var property in input.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
