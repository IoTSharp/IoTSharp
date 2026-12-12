#nullable enable

using System;
using System.Collections.Generic;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Contracts.Semantic;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Devices.Health;

/// <summary>验证已有 Edge 健康探测回执的只读观测合同。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class EdgeHealthObservationTests(AppFixture fixture)
{
    /// <summary>验证执行状态、接收时间和租户客户边界。</summary>
    [Fact(Timeout = 60000)]
    public async Task GetHealthObservations_AdaptsOnlyScopedHealthProbeReceipts()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        using var management = fixture.CreateClient();
        var gatewayId = (await fixture.CreateDeviceAsync(management, $"health-edge-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var otherId = (await fixture.CreateDeviceAsync(management, $"health-edge-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var olderAt = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);
        var latestAt = olderAt.AddMinutes(5);
        var latestId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var gateway = await db.Device.Include(item => item.Tenant)
                .SingleAsync(item => item.Id == gatewayId, cancellation.Token);
            var otherCustomer = new Customer { Name = $"health-other-{Guid.NewGuid():N}", Tenant = gateway.Tenant };
            db.Customer.Add(otherCustomer);

            var probe = new EdgeTask
            {
                Id = Guid.NewGuid(),
                GatewayId = gatewayId,
                TaskType = EdgeTaskType.HealthProbe,
                TargetType = EdgeTaskTargetType.EdgeNode,
                TenantId = gateway.TenantId,
                CustomerId = gateway.CustomerId
            };
            var update = new EdgeTask
            {
                Id = Guid.NewGuid(),
                GatewayId = gatewayId,
                TaskType = EdgeTaskType.SoftwareUpdate,
                TargetType = EdgeTaskTargetType.EdgeNode,
                TenantId = gateway.TenantId,
                CustomerId = gateway.CustomerId
            };
            db.EdgeTasks.AddRange(probe, update);
            db.EdgeTaskReceipts.AddRange(
                CreateReceipt(probe, Guid.NewGuid(), olderAt, EdgeTaskStatus.Running, gateway.CustomerId),
                CreateReceipt(probe, latestId, latestAt, EdgeTaskStatus.Succeeded, gateway.CustomerId),
                CreateReceipt(probe, Guid.NewGuid(), latestAt.AddMinutes(1), EdgeTaskStatus.Failed, otherCustomer.Id),
                CreateReceipt(update, Guid.NewGuid(), latestAt.AddMinutes(2), EdgeTaskStatus.Succeeded, gateway.CustomerId));
            await db.SaveChangesAsync(cancellation.Token);
        }

        var history = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations", cancellation.Token);
        Assert.Equal((int)ApiCode.Success, history!.Code);
        Assert.Collection(history.Data!,
            item =>
            {
                Assert.Equal($"edge-task-receipt:{latestId:D}", item.ObservationId);
                Assert.Equal(gatewayId, item.DeviceId);
                Assert.Equal("iotsharp.edge.health-probe.execution-status", item.SemanticId);
                Assert.Equal(HealthObservationSourceType.External, item.Source.Type);
                Assert.Equal("iotsharp:edge-task-receipt", item.Source.Id);
                Assert.Equal(new DateTimeOffset(latestAt), item.ReceivedAt);
                Assert.Equal(nameof(EdgeTaskStatus.Succeeded), item.Value?.GetString());
                Assert.Null(item.ObservedAt);
                Assert.Equal(QualityStatus.Unknown, item.Quality);
                Assert.Equal(HealthObservationFreshness.Unknown, item.GetFreshness(DateTimeOffset.UtcNow));
                Assert.True(HealthObservationContractValidation.TryValidate(item, out var error), error);
            },
            item => Assert.Equal(nameof(EdgeTaskStatus.Running), item.StatusCode));

        var limited = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations?limit=1", cancellation.Token);
        Assert.Equal(history.Data![0].ObservationId, Assert.Single(limited!.Data!).ObservationId);
        var other = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{otherId}/HealthObservations", cancellation.Token);
        Assert.Equal((int)ApiCode.Success, other!.Code);
        Assert.Empty(other.Data!);
    }

    /// <summary>验证未上报新合同的旧状态属性仍可映射为 Gateway 健康观测。</summary>
    [Fact(Timeout = 60000)]
    public async Task GetHealthObservations_AdaptsLegacyGatewayStateAttributes()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        using var management = fixture.CreateClient();
        var gatewayId = (await fixture.CreateDeviceAsync(management, $"health-legacy-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var observedAt = new DateTime(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AttributeLatest.Add(new AttributeLatest
            {
                DeviceId = gatewayId,
                Catalog = DataCatalog.AttributeLatest,
                KeyName = Constants._Connected,
                DataSide = DataSide.ServerSide,
                Type = DataType.Boolean,
                DateTime = observedAt,
                Value_Boolean = true
            });
            await db.SaveChangesAsync(cancellation.Token);
        }

        var response = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations", cancellation.Token);

        Assert.Equal((int)ApiCode.Success, response!.Code);
        var observation = Assert.Single(response.Data!, item => item.SemanticId == "iotsharp.device.connectivity.connected");
        Assert.Equal(gatewayId, observation.DeviceId);
        Assert.Equal(HealthObservationSourceType.Gateway, observation.Source.Type);
        Assert.Equal(gatewayId.ToString("D"), observation.Source.Id);
        Assert.Null(observation.ObservedAt);
        Assert.Equal(new DateTimeOffset(observedAt), observation.ReceivedAt);
        Assert.Equal(true, observation.Value?.GetBoolean());
        Assert.True(HealthObservationContractValidation.TryValidate(observation, out var error), error);
    }

    private static EdgeTaskReceipt CreateReceipt(EdgeTask task, Guid id, DateTime receivedAt, EdgeTaskStatus status, Guid? customerId)
        => new()
        {
            Id = id,
            TaskId = task.Id,
            GatewayId = task.GatewayId,
            TargetType = task.TargetType,
            TenantId = task.TenantId,
            CustomerId = customerId,
            ReportedAt = receivedAt.AddSeconds(-1),
            ReceivedAt = receivedAt,
            Status = status
        };
}
