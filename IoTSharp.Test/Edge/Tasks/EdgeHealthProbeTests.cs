#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Edge.Tasks;

/// <summary>
/// 验证管理端诊断任务入口与 EdgeTask 回执、健康观测之间的闭环。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class EdgeHealthProbeTests(AppFixture fixture)
{
    /// <summary>
    /// 管理端创建 HealthProbe，执行端拉取并回执后，任务状态和健康观测均可回读。
    /// </summary>
    [Fact(Timeout = 90000)]
    public async Task HealthProbeEndpoint_CreatesTaskPullsReceiptAndExposesStatus()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        using var management = fixture.CreateClient();
        using var runtime = fixture.CreateClient();
        var created = await fixture.CreateDeviceAsync(
            management,
            $"health-probe-{Guid.NewGuid():N}",
            DeviceType.Gateway);
        var gatewayId = created.Data!.Id;
        var accessToken = await fixture.GetDeviceAccessTokenAsync(management, gatewayId);
        runtime.DefaultRequestHeaders.TryAddWithoutValidation("X-Edge-Access-Token", accessToken);
        await fixture.AuthorizeClientAsync(management);

        var taskId = Guid.NewGuid();
        using var dispatchResponse = await management.PostAsJsonAsync(
            $"/api/EdgeTask/HealthProbe/{gatewayId}",
            new EdgeDiagnosticRequestDto
            {
                TaskId = taskId,
                Probe = "health",
                Parameters = new Dictionary<string, object>
                {
                    ["scope"] = "runtime"
                },
                Metadata = new Dictionary<string, string>
                {
                    ["test"] = "o2-health-probe"
                }
            },
            cancellation.Token);
        var dispatched = await ReadApiResultAsync<EdgeTaskRequestDto>(dispatchResponse, cancellation.Token);
        Assert.Equal((int)ApiCode.Success, dispatched.Code);
        Assert.NotNull(dispatched.Data);
        Assert.Equal(taskId, dispatched.Data!.TaskId);
        Assert.Equal(EdgeTaskType.HealthProbe, dispatched.Data.TaskType);
        Assert.Equal(gatewayId, dispatched.Data.Address.DeviceId);
        Assert.Equal(EdgeTaskTargetType.GatewayRuntime, dispatched.Data.Address.TargetType);
        Assert.EndsWith(":gateway", dispatched.Data.Address.TargetKey, StringComparison.Ordinal);
        Assert.Equal("health", GetString(dispatched.Data.Parameters["probe"]));

        var pulled = await runtime.GetFromJsonAsync<ApiResult<List<EdgeTaskRequestDto>>>(
            $"/api/EdgeTask/Dispatch/{accessToken}",
            cancellation.Token);
        Assert.NotNull(pulled);
        Assert.Equal((int)ApiCode.Success, pulled!.Code);
        var task = Assert.Single(pulled.Data!, item => item.TaskId == taskId);

        using var acceptedResponse = await runtime.PostAsJsonAsync(
            $"/api/EdgeTask/Dispatch/{accessToken}/Accept",
            new EdgeTaskReceiptDto
            {
                ContractVersion = EdgeNodeContractVersions.EdgeTaskV1,
                TaskId = task.TaskId,
                TargetType = task.Address.TargetType,
                TargetKey = task.Address.TargetKey,
                RuntimeType = task.Address.RuntimeType,
                InstanceId = task.Address.InstanceId,
                Status = EdgeTaskStatus.Accepted,
                ReportedAt = DateTime.UtcNow
            },
            cancellation.Token);
        var accepted = await ReadApiResultAsync<object>(acceptedResponse, cancellation.Token);
        Assert.Equal((int)ApiCode.Success, accepted.Code);

        using var runningResponse = await runtime.PostAsJsonAsync(
            "/api/EdgeTask/Receipt",
            new EdgeTaskReceiptDto
            {
                ContractVersion = EdgeNodeContractVersions.EdgeTaskV1,
                TaskId = task.TaskId,
                TargetType = task.Address.TargetType,
                TargetKey = task.Address.TargetKey,
                RuntimeType = task.Address.RuntimeType,
                InstanceId = task.Address.InstanceId,
                Status = EdgeTaskStatus.Running,
                Progress = 50,
                ReportedAt = DateTime.UtcNow
            },
            cancellation.Token);
        var running = await ReadApiResultAsync<EdgeTaskReceiptDto>(runningResponse, cancellation.Token);
        Assert.Equal((int)ApiCode.Success, running.Code);

        using var receiptResponse = await runtime.PostAsJsonAsync(
            "/api/EdgeTask/Receipt",
            new EdgeTaskReceiptDto
            {
                ContractVersion = EdgeNodeContractVersions.EdgeTaskV1,
                TaskId = task.TaskId,
                TargetType = task.Address.TargetType,
                TargetKey = task.Address.TargetKey,
                RuntimeType = task.Address.RuntimeType,
                InstanceId = task.Address.InstanceId,
                Status = EdgeTaskStatus.Succeeded,
                Message = "health probe passed",
                ReportedAt = DateTime.UtcNow.AddSeconds(1),
                Result = new Dictionary<string, object>
                {
                    ["probe"] = "health",
                    ["passed"] = true
                }
            },
            cancellation.Token);
        var receipt = await ReadApiResultAsync<EdgeTaskReceiptDto>(receiptResponse, cancellation.Token);
        Assert.True(receipt.Code == (int)ApiCode.Success, receipt.Msg);
        Assert.Equal(EdgeTaskStatus.Succeeded, receipt.Data!.Status);

        var diagnostics = await management.GetFromJsonAsync<ApiResult<PagedData<EdgeTaskDto>>>(
            $"/api/EdgeTask/HealthProbe/{gatewayId}?limit=10",
            cancellation.Token);
        Assert.NotNull(diagnostics);
        Assert.Equal((int)ApiCode.Success, diagnostics!.Code);
        var diagnostic = Assert.Single(diagnostics.Data!.rows, item => item.TaskId == taskId);
        Assert.Equal(EdgeTaskStatus.Succeeded, diagnostic.Status);
        Assert.Equal("runtime", GetString(diagnostic.Parameters["scope"]));
        Assert.Equal("health", GetString(diagnostic.Parameters["probe"]));
        Assert.NotNull(diagnostic.LastReceiptAt);

        var diagnosticReceipt = await management.GetFromJsonAsync<ApiResult<EdgeTaskReceiptDto>>(
            $"/api/EdgeTask/HealthProbe/{gatewayId}/{taskId}/Receipt",
            cancellation.Token);
        Assert.NotNull(diagnosticReceipt);
        Assert.Equal((int)ApiCode.Success, diagnosticReceipt!.Code);
        Assert.NotNull(diagnosticReceipt.Data);
        Assert.Equal(EdgeTaskStatus.Succeeded, diagnosticReceipt.Data!.Status);
        Assert.Equal("health", GetString(diagnosticReceipt.Data.Result["probe"]));
        Assert.Equal("true", GetString(diagnosticReceipt.Data.Result["passed"]));
        Assert.Equal("RuntimeAuthenticated", diagnosticReceipt.Data.Metadata["receiptSource"]);

        var observations = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations?limit=10",
            cancellation.Token);
        Assert.NotNull(observations);
        Assert.Equal((int)ApiCode.Success, observations!.Code);
        Assert.Contains(observations.Data!, item =>
            item.SemanticId == "iotsharp.edge.health-probe.execution-status"
            && item.StatusCode == nameof(EdgeTaskStatus.Succeeded)
            && item.Value?.GetString() == nameof(EdgeTaskStatus.Succeeded));

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.True(await db.AuditLog.AnyAsync(log =>
            log.ObjectID == taskId
            && log.ObjectType == ObjectType.EdgeTask
            && log.ActionName == "EdgeTaskDispatch", cancellation.Token));
    }

    /// <summary>
    /// 诊断入口拒绝未纳入当前 O2 合同的探测类型。
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task HealthProbeEndpoint_RejectsUnsupportedProbe()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var management = fixture.CreateClient();
        var created = await fixture.CreateDeviceAsync(
            management,
            $"health-probe-invalid-{Guid.NewGuid():N}",
            DeviceType.Gateway);
        await fixture.AuthorizeClientAsync(management);

        using var response = await management.PostAsJsonAsync(
            $"/api/EdgeTask/HealthProbe/{created.Data!.Id}",
            new EdgeDiagnosticRequestDto { Probe = "shell" },
            cancellation.Token);
        var result = await ReadApiResultAsync<EdgeTaskRequestDto>(response, cancellation.Token);

        Assert.Equal((int)ApiCode.InValidData, result.Code);
        Assert.Contains("health", result.Msg, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} for {response.RequestMessage?.Method} {response.RequestMessage?.RequestUri}");
        var result = await response.Content.ReadFromJsonAsync<ApiResult<T>>(cancellationToken);
        Assert.NotNull(result);
        return result!;
    }

    private static string? GetString(object? value)
    {
        return value is System.Text.Json.JsonElement element
            ? element.ValueKind == System.Text.Json.JsonValueKind.String ? element.GetString() : element.GetRawText()
            : value?.ToString();
    }
}
