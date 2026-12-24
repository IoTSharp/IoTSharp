using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using IoTSharp.Contracts;
using Xunit;

namespace IoTSharp.Test.Contracts;

/// <summary>覆盖 M6-A 规则链运行时合同的本地边界。</summary>
public sealed class RuleChainContractTests
{
    private static readonly DateTimeOffset OccurredAt = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset ReceivedAt = OccurredAt.AddSeconds(1);

    [Fact]
    public void RuleMessage_SerializesV1EnvelopeAndRetainsPrimaryOriginator()
    {
        var message = CreateMessage();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var json = JsonSerializer.Serialize(message, options);
        var roundTrip = JsonSerializer.Deserialize<RuleMessage>(json, options);

        Assert.NotNull(roundTrip);
        Assert.Equal(RuleMessage.Version, roundTrip!.ContractVersion);
        Assert.Equal(message.MessageId, roundTrip.MessageId);
        Assert.Equal(message.TraceId, roundTrip.TraceId);
        Assert.Equal(message.TenantId, roundTrip.TenantId);
        Assert.Equal(message.PrimaryOriginator, roundTrip.PrimaryOriginator);
        Assert.Equal(RuleOriginatorType.Device, roundTrip.PrimaryOriginator.Type);
        Assert.Equal(message.MessageType, roundTrip.MessageType);
        Assert.Equal(JsonValueKind.Object, roundTrip.Payload.ValueKind);
        Assert.Equal("42", roundTrip.Payload.GetProperty("temperature").GetRawText());
        Assert.Equal("site-a", roundTrip.Metadata["site"] .GetString());
        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("Originator", out _));
        Assert.True(document.RootElement.TryGetProperty("primaryOriginator", out _));
    }

    [Fact]
    public void RuleMessage_AllowsOneOriginatorAndControlledContext()
    {
        var message = CreateMessage() with
        {
            Context = new RuleMessageContext
            {
                ProductId = Guid.NewGuid(),
                AssetId = Guid.NewGuid(),
                GatewayId = Guid.NewGuid(),
                EdgeNodeId = Guid.NewGuid(),
                CollectionTemplateId = Guid.NewGuid()
            }
        };

        Assert.True(RuleChainContractValidation.TryValidate(message, out var error), error);
        Assert.Equal(message.PrimaryOriginator, message.Originator);
        Assert.NotEqual(message.PrimaryOriginator.Id, message.Context.AssetId);
    }

    [Fact]
    public void RuleRelation_ExposesCoreKindsAndValidatesCustomName()
    {
        var core = new[]
        {
            RuleRelation.Success,
            RuleRelation.Failure,
            RuleRelation.Timeout,
            RuleRelation.Error,
            RuleRelation.Unmatched
        };

        Assert.Equal(
            new[]
            {
                RuleRelationKind.Success,
                RuleRelationKind.Failure,
                RuleRelationKind.Timeout,
                RuleRelationKind.Error,
                RuleRelationKind.Unmatched
            },
            core.Select(relation => relation.Kind));
        Assert.All(core, relation =>
            Assert.True(RuleChainContractValidation.TryValidate(relation, out var error), error));

        var custom = RuleRelation.Create(RuleRelationKind.Custom, "threshold");
        Assert.True(RuleChainContractValidation.TryValidate(custom, out var customError), customError);

        var unnamed = RuleRelation.Create(RuleRelationKind.Custom);
        Assert.False(RuleChainContractValidation.TryValidate(unnamed, out var error));
        Assert.Contains("relation.name", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RuleNodeManifest_RegistryOnlyStoresValidatedVersionedNodes()
    {
        var manifest = new RuleNodeManifest
        {
            NodeType = "standard.filter",
            Category = "filter",
            DisplayName = "Filter",
            NodeVersion = "1.0.0",
            Inputs = new[]
            {
                new RuleNodePort
                {
                    Name = "input",
                    Schema = JsonSerializer.SerializeToElement(new { type = "object" })
                }
            },
            Outputs = new[]
            {
                new RuleNodePort
                {
                    Name = "success",
                    Schema = JsonSerializer.SerializeToElement(new { type = "object" })
                }
            },
            ConfigurationSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
            DefaultConfiguration = JsonSerializer.SerializeToElement(new { }),
            Permissions = new[] { "rule.read" },
            SideEffects = Array.Empty<string>(),
            SecretReferences = Array.Empty<string>()
        };

        Assert.True(RuleChainContractValidation.TryValidate(manifest, out var validationError), validationError);
        var registry = new RuleNodeManifestRegistry();
        Assert.True(registry.TryRegister(manifest, out var registerError), registerError);
        Assert.True(registry.TryGet(manifest.NodeType, manifest.NodeVersion, out var registered));
        Assert.Equal(manifest, registered);
        Assert.Single(registry.Snapshot());

        var invalid = manifest with
        {
            Inputs = new[] { manifest.Inputs[0], manifest.Inputs[0] }
        };
        Assert.False(registry.TryRegister(invalid, out var invalidError));
        Assert.Contains("duplicate", invalidError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuleExecution_RequiresStepTraceToUseSameExecutionAndTrace()
    {
        var executionId = "execution-1";
        var traceId = "trace-1";
        var execution = new RuleExecution
        {
            ExecutionId = executionId,
            TraceId = traceId,
            TenantId = Guid.NewGuid(),
            RuleChainId = "health-chain",
            RuleChainVersion = "v1",
            MessageId = "message-1",
            Status = RuleExecutionStatus.Succeeded,
            StartedAt = OccurredAt,
            CompletedAt = ReceivedAt,
            Steps = new[]
            {
                CreateStep("step-1", executionId, traceId, "filter", RuleStepStatus.Succeeded,
                    RuleRelation.Success),
                CreateStep("step-2", executionId, traceId, "alarm", RuleStepStatus.Succeeded,
                    RuleRelation.Success)
            }
        };

        Assert.True(RuleChainContractValidation.TryValidate(execution, out var error), error);

        var mismatched = execution with
        {
            Steps = new[]
            {
                execution.Steps[0],
                execution.Steps[1] with { TraceId = "other-trace" }
            }
        };
        Assert.False(RuleChainContractValidation.TryValidate(mismatched, out var mismatchError));
        Assert.Contains("trace", mismatchError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuleMessageCompatibility_ReadsLegacyEventEnvelope()
    {
        var tenantId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var json = $$"""
            {
              "eventId": "legacy-event-1",
              "bizid": "legacy-trace-1",
              "eventName": "telemetry",
              "tenantId": "{{tenantId}}",
              "deviceId": "{{deviceId}}",
              "payload": { "temperature": 42 },
              "createrDateTime": "{{OccurredAt:O}}",
              "metadata": { "source": "legacy" }
            }
            """;
        using var document = JsonDocument.Parse(json);

        var read = RuleMessageCompatibility.TryRead(document.RootElement, out var message, out var error);

        Assert.True(read, error);
        Assert.Equal(RuleMessage.Version, message.ContractVersion);
        Assert.Equal("legacy-event-1", message.MessageId);
        Assert.Equal("legacy-trace-1", message.TraceId);
        Assert.Equal(tenantId, message.TenantId);
        Assert.Equal(deviceId, message.PrimaryOriginator.Id);
        Assert.Equal(RuleOriginatorType.Device, message.PrimaryOriginator.Type);
        Assert.Equal("telemetry", message.MessageType);
        Assert.Equal("42", message.Payload.GetProperty("temperature").GetRawText());
        Assert.Equal("legacy", message.Metadata["source"].GetString());
    }

    [Theory]
    [InlineData("", "messageId")]
    [InlineData(" ", "messageId")]
    public void RuleMessageValidation_RejectsMissingRequiredIdentity(string messageId, string expectedField)
    {
        var message = CreateMessage() with { MessageId = messageId };

        Assert.False(RuleChainContractValidation.TryValidate(message, out var error));
        Assert.Contains(expectedField, error, StringComparison.Ordinal);
    }

    [Fact]
    public void RuleChainValidation_RejectsInvalidTimestampAndRedactsSecrets()
    {
        var invalid = CreateMessage() with { ReceivedAt = OccurredAt.AddSeconds(-1) };
        Assert.False(RuleChainContractValidation.TryValidate(invalid, out var timestampError));
        Assert.Contains("receivedAt", timestampError, StringComparison.Ordinal);

        var redacted = RuleChainContractValidation.RedactError(new RuleError
        {
            Code = "node_failed",
            Message = "request token=abc123 failed",
            StackTrace = "password: hunter2",
            Details = new Dictionary<string, string>
            {
                ["apiKey"] = "apiKey=secret-value",
                ["token"] = "raw-secret-value",
                ["safe"] = "kept"
            }
        });

        Assert.DoesNotContain("abc123", redacted.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", redacted.StackTrace, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", redacted.Details["apiKey"], StringComparison.Ordinal);
        Assert.Equal("***", redacted.Details["token"]);
        Assert.Equal("kept", redacted.Details["safe"]);
    }

    private static RuleMessage CreateMessage()
    {
        return new RuleMessage
        {
            MessageId = "message-1",
            TraceId = "trace-1",
            TenantId = Guid.NewGuid(),
            PrimaryOriginator = new RuleMessageOriginator
            {
                Type = RuleOriginatorType.Device,
                Id = Guid.NewGuid()
            },
            MessageType = "telemetry",
            Payload = JsonSerializer.SerializeToElement(new { temperature = 42 }),
            Metadata = new Dictionary<string, JsonElement>
            {
                ["site"] = JsonSerializer.SerializeToElement("site-a")
            },
            OccurredAt = OccurredAt,
            ReceivedAt = ReceivedAt
        };
    }

    private static RuleStepTrace CreateStep(
        string stepId,
        string executionId,
        string traceId,
        string nodeType,
        RuleStepStatus status,
        RuleRelation relation)
    {
        return new RuleStepTrace
        {
            StepId = stepId,
            ExecutionId = executionId,
            TraceId = traceId,
            NodeId = stepId,
            NodeType = nodeType,
            Status = status,
            Relation = relation,
            StartedAt = OccurredAt,
            CompletedAt = ReceivedAt,
            Input = JsonSerializer.SerializeToElement(new { temperature = 42 }),
            Output = JsonSerializer.SerializeToElement(new { accepted = true })
        };
    }
}
