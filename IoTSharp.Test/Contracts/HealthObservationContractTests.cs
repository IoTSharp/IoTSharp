#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using IoTSharp.Contracts;
using IoTSharp.Contracts.Semantic;
using Xunit;

namespace IoTSharp.Test.Contracts;

/// <summary>验证设备健康观测 v1 的线上格式、向后兼容输入和新鲜度边界。</summary>
public sealed class HealthObservationContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Sample_RoundTripsSemanticPointAndSource()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "health-observation.v1.sample.json"));
        var observation = Assert.IsType<HealthObservationDto>(JsonSerializer.Deserialize<HealthObservationDto>(json, JsonOptions));
        Assert.True(HealthObservationContractValidation.TryValidate(observation, out var error), error);
        Assert.Equal(HealthObservationDto.Version, observation.ContractVersion);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), observation.DeviceId);
        Assert.Equal(HealthObservationSourceType.EdgeNode, observation.Source.Type);
        Assert.Equal("22222222-2222-2222-2222-222222222222", observation.Source.Id);
        Assert.Equal("temperature-sensor", observation.ComponentKey);
        Assert.Equal("lane.temperature", observation.SemanticId);
        Assert.Equal("Cel", observation.Unit);
        Assert.Equal("lane-health-1", observation.MappingVersion);
        Assert.Equal(23.5, observation.Value!.Value.GetDouble());
        Assert.Equal(235, observation.RawValue!.Value.GetInt32());
        Assert.Equal(QualityStatus.Good, observation.Quality);

        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(observation, JsonOptions));
        Assert.Equal("good", wire.RootElement.GetProperty("quality").GetString());
        Assert.Equal("EdgeNode", wire.RootElement.GetProperty("source").GetProperty("type").GetString());

        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "health-observation.v1.schema.json")));
        Assert.Equal(observation.ContractVersion,
            schema.RootElement.GetProperty("properties").GetProperty("contractVersion").GetProperty("const").GetString());
    }

    [Fact]
    public void MissingLegacyTimingAndQualityRemainUnknown()
    {
        var json = """
            {
              "contractVersion": "health-observation-v1",
              "observationId": "legacy-1",
              "deviceId": "11111111-1111-1111-1111-111111111111",
              "semanticId": "lane.temperature",
              "source": { "type": "Device", "id": "11111111-1111-1111-1111-111111111111" },
              "receivedAt": "2026-12-09T01:00:02Z"
            }
            """;
        var observation = Assert.IsType<HealthObservationDto>(JsonSerializer.Deserialize<HealthObservationDto>(json, JsonOptions));

        Assert.True(HealthObservationContractValidation.TryValidate(observation, out var error), error);
        Assert.Null(observation.ObservedAt);
        Assert.Null(observation.MappingVersion);
        Assert.Equal(QualityStatus.Unknown, observation.Quality);
        Assert.Equal(HealthObservationFreshness.Unknown, observation.GetFreshness(observation.ReceivedAt.AddHours(1)));
    }

    [Fact]
    public void Freshness_UsesQueryClockAndSamplingDeadline()
    {
        var observation = CreateObservation();
        var expiresAt = observation.ExpiresAt!.Value;
        Assert.Equal(HealthObservationFreshness.Unknown, observation.GetFreshness(observation.ReceivedAt.AddTicks(-1)));
        Assert.Equal(HealthObservationFreshness.Fresh, observation.GetFreshness(observation.ReceivedAt));
        Assert.Equal(HealthObservationFreshness.Fresh, observation.GetFreshness(expiresAt.AddTicks(-1)));
        Assert.Equal(HealthObservationFreshness.Stale, observation.GetFreshness(expiresAt));

        var replayed = observation with { ReceivedAt = expiresAt.AddMinutes(10) };
        Assert.True(HealthObservationContractValidation.TryValidate(replayed, out var error), error);
        Assert.Equal(HealthObservationFreshness.Stale, replayed.GetFreshness(replayed.ReceivedAt));
    }

    [Fact]
    public void Validation_RejectsInvalidSourceAndExpiry()
    {
        var observation = CreateObservation();

        var invalidSource = observation with { Source = observation.Source with { Id = "collector-1" } };
        Assert.False(HealthObservationContractValidation.TryValidate(invalidSource, out var sourceError));
        Assert.Contains("source.id", sourceError, StringComparison.Ordinal);

        Assert.False(HealthObservationContractValidation.TryValidate(
            observation with { ObservedAt = null }, out var missingTimeError));
        Assert.Contains("observedAt", missingTimeError, StringComparison.Ordinal);

        Assert.False(HealthObservationContractValidation.TryValidate(
            observation with { ExpiresAt = observation.ObservedAt }, out var expiryError));
        Assert.Contains("later than", expiryError, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_RejectsDeviceSourceForAnotherDevice()
    {
        var observation = CreateObservation() with
        {
            Source = new HealthObservationSourceDto
            {
                Type = HealthObservationSourceType.Device,
                Id = Guid.NewGuid().ToString("D")
            }
        };

        Assert.False(HealthObservationContractValidation.TryValidate(observation, out var error));
        Assert.Contains("match deviceId", error, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoryPolicy_DeduplicatesReplayAndOrdersOutOfOrderReceipts()
    {
        var first = CreateObservation() with
        {
            ObservationId = "first",
            ReceivedAt = new DateTimeOffset(2026, 12, 9, 1, 0, 2, TimeSpan.Zero)
        };
        var replay = first with { ReceivedAt = first.ReceivedAt.AddSeconds(1) };
        var older = CreateObservation() with
        {
            ObservationId = "older",
            ReceivedAt = first.ReceivedAt.AddSeconds(-1)
        };

        var normalized = HealthObservationHistoryPolicy.Normalize(
            new List<HealthObservationDto> { older, first, replay, first }, limit: 10);

        Assert.Equal(new[] { "first", "older" }, normalized.Select(item => item.ObservationId));
        Assert.Equal(replay.ReceivedAt, normalized[0].ReceivedAt);
    }

    private static HealthObservationDto CreateObservation()
    {
        var sourceId = Guid.NewGuid();
        var observedAt = new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero);
        return new HealthObservationDto
        {
            ObservationId = "observation-1",
            DeviceId = Guid.NewGuid(),
            SemanticId = "lane.temperature",
            Source = new HealthObservationSourceDto { Type = HealthObservationSourceType.EdgeNode, Id = sourceId.ToString("D") },
            ObservedAt = observedAt,
            ReceivedAt = observedAt.AddSeconds(1),
            ExpiresAt = observedAt.AddMinutes(5)
        };
    }
}
