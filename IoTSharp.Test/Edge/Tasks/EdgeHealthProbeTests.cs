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
            $"/api/Edge/{gatewayId}/HealthObservations?limit=10&taskId={taskId}",
            cancellation.Token);
        Assert.NotNull(observations);
        Assert.Equal((int)ApiCode.Success, observations!.Code);
        Assert.Equal(3, observations.Data!.Count);
        var unrelated = await management.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations?taskId={Guid.NewGuid()}", cancellation.Token);
        Assert.Equal((int)ApiCode.Success, unrelated!.Code);
        Assert.Empty(unrelated.Data!);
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

    /// <summary>通过独立运行时客户端完成注册、心跳和能力声明，核验诊断幂等键绑定的实际实例。</summary>
    [Fact(Timeout = 90000)]
    public async Task RegisteredProbe_ReplaysOnceAndRejectsChangedPayloadOrInstance()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = deadline.Token;
        using var management = fixture.CreateClient();
        using var runtime = fixture.CreateClient();
        var gatewayId = (await fixture.CreateDeviceAsync(management, $"probe-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var token = await fixture.GetDeviceAccessTokenAsync(management, gatewayId);
        var registration = new EdgeRegistrationDto
        {
            RuntimeType = EdgeRuntimeTypes.Collector,
            InstanceId = "Collector-A",
            Version = "2.1-test"
        };
        using var registered = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Register", registration, ct);
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<EdgeRegistrationResultDto>(registered, ct)).Code);
        using var heartbeat = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Heartbeat",
            new EdgeHeartbeatDto { InstanceId = registration.InstanceId, Healthy = true }, ct);
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<object>(heartbeat, ct)).Code);
        using var capabilities = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Capabilities",
            new EdgeCapabilityReportDto
            {
                RuntimeType = registration.RuntimeType,
                InstanceId = registration.InstanceId,
                Tasks = [nameof(EdgeTaskType.HealthProbe)]
            }, ct);
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<object>(capabilities, ct)).Code);
        var snapshot = await management.GetFromJsonAsync<ApiResult<EdgeCapabilityDto>>($"/api/Edge/{gatewayId}/Capability", ct);
        Assert.Equal(registration.InstanceId, snapshot!.Data!.InstanceId);
        Assert.Equal(registration.Version, snapshot.Data.Version);
        Assert.Contains(nameof(EdgeTaskType.HealthProbe), snapshot.Data.Tasks);

        var id = Guid.NewGuid();
        var url = $"/api/EdgeTask/HealthProbe/{gatewayId}";
        var request = new EdgeDiagnosticRequestDto
        {
            TaskId = id,
            Parameters = new() { ["scope"] = "runtime", ["PROBE"] = "ignored" },
            Metadata = new() { ["DiagnosticSource"] = "ignored" }
        };
        using var created = await management.PostAsJsonAsync(url, request, ct);
        var first = await ReadApiResultAsync<EdgeTaskRequestDto>(created, ct);
        Assert.Equal((int)ApiCode.Success, first.Code);
        Assert.Equal(EdgeTaskTargetType.EdgeNode, first.Data!.Address.TargetType);
        Assert.Equal($"{gatewayId}:collector:Collector-A", first.Data.Address.TargetKey);
        Assert.Equal("health", GetString(first.Data.Parameters["probe"]));
        Assert.Equal("management-health-probe", first.Data.Metadata["diagnosticSource"]);
        using var replay = await management.PostAsJsonAsync(url, request, ct);
        var same = await ReadApiResultAsync<EdgeTaskRequestDto>(replay, ct);
        Assert.Equal((int)ApiCode.Success, same.Code);
        Assert.Equal(first.Data.CreatedAt, same.Data!.CreatedAt);
        Assert.Equal(id, same.Data.TaskId);

        request.Parameters["scope"] = "changed";
        await AssertRejectedAsync(management, url, request, ct);
        request.Parameters["scope"] = "runtime";
        registration.InstanceId = "collector-a";
        using var replaced = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Register", registration, ct);
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<EdgeRegistrationResultDto>(replaced, ct)).Code);

        using var staleHeartbeat = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Heartbeat",
            new EdgeHeartbeatDto { InstanceId = "Collector-A", Healthy = true }, ct);
        Assert.Equal((int)ApiCode.InValidData, (await ReadApiResultAsync<object>(staleHeartbeat, ct)).Code);
        using var staleCapabilities = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Capabilities",
            new EdgeCapabilityReportDto
            {
                RuntimeType = registration.RuntimeType,
                InstanceId = "Collector-A",
                Tasks = [nameof(EdgeTaskType.HealthProbe)]
            }, ct);
        Assert.Equal((int)ApiCode.InValidData, (await ReadApiResultAsync<object>(staleCapabilities, ct)).Code);
        var current = await management.GetFromJsonAsync<ApiResult<EdgeRuntimeStatusDto>>($"/api/Edge/{gatewayId}/RuntimeStatus", ct);
        Assert.Equal("collector-a", current!.Data!.InstanceId);

        await AssertRejectedAsync(management, url, request, ct);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var saved = await db.EdgeTasks.AsNoTracking().SingleAsync(t => t.Id == id, ct);
        Assert.Equal("Collector-A", saved.InstanceId);
        Assert.Equal(gatewayId, saved.EdgeNodeId);
        Assert.Equal(1, await db.AuditLog.CountAsync(a => a.ObjectID == id && a.ActionName == "EdgeTaskDispatch", ct));
    }

    /// <summary>保留键计入总数，同名键不允许按大小写混用，错误请求不生成任务。</summary>
    [Fact(Timeout = 60000)]
    public async Task ProbeBounds_RejectAmbiguousKeysAndOverflowAfterNormalization()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var management = fixture.CreateClient();
        var gatewayId = (await fixture.CreateDeviceAsync(management, $"bounds-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var url = $"/api/EdgeTask/HealthProbe/{gatewayId}";
        var request = new EdgeDiagnosticRequestDto { Parameters = new() { ["scope"] = 1, ["Scope"] = 2 } };
        await AssertRejectedAsync(management, url, request, deadline.Token);
        request.Parameters = Enumerable.Range(1, 32).ToDictionary(i => $"p{i}", i => (object)i);
        await AssertRejectedAsync(management, url, request, deadline.Token);
        request.Parameters.Clear();
        request.Metadata = new() { ["key"] = "1", ["KEY"] = "2" };
        await AssertRejectedAsync(management, url, request, deadline.Token);
        request.Metadata = Enumerable.Range(1, 32).ToDictionary(i => $"m{i}", i => "value");
        await AssertRejectedAsync(management, url, request, deadline.Token);
        var list = await management.GetFromJsonAsync<ApiResult<PagedData<EdgeTaskDto>>>(url, deadline.Token);
        Assert.Equal((int)ApiCode.Success, list!.Code);
        Assert.Empty(list.Data!.rows);
    }

    /// <summary>同网关内的其他任务不能经诊断入口回显请求，错配任务的回执不可见。</summary>
    [Fact(Timeout = 60000)]
    public async Task ProbeScope_RejectsTaskTypeCollisionAndMismatchedReceiptOwner()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var ct = deadline.Token;
        using var client = fixture.CreateClient();
        var gatewayId = (await fixture.CreateDeviceAsync(client, $"scope-{Guid.NewGuid():N}", DeviceType.Gateway)).Data!.Id;
        var url = $"/api/EdgeTask/HealthProbe/{gatewayId}";
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var gateway = await db.Device.Include(d => d.Tenant).SingleAsync(d => d.Id == gatewayId, ct);
            var other = new Customer { Tenant = gateway.Tenant, Name = $"customer-{Guid.NewGuid():N}" };
            db.Customer.Add(other);
            db.EdgeTasks.Add(new EdgeTask
            {
                Id = id,
                GatewayId = gatewayId,
                TenantId = gateway.TenantId,
                CustomerId = gateway.CustomerId,
                TaskType = EdgeTaskType.SoftwareUpdate,
                TargetType = EdgeTaskTargetType.GatewayRuntime
            });
            db.EdgeTasks.Add(new EdgeTask
            {
                Id = otherId,
                GatewayId = gatewayId,
                TenantId = gateway.TenantId,
                CustomerId = other.Id,
                TaskType = EdgeTaskType.HealthProbe,
                TargetType = EdgeTaskTargetType.EdgeNode
            });
            db.EdgeTaskReceipts.Add(new EdgeTaskReceipt
            {
                Id = Guid.NewGuid(),
                TaskId = otherId,
                GatewayId = gatewayId,
                TenantId = gateway.TenantId,
                CustomerId = gateway.CustomerId,
                Status = EdgeTaskStatus.Failed,
                ReportedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync(ct);
        }
        await AssertRejectedAsync(client, url, new EdgeDiagnosticRequestDto { TaskId = id }, ct);
        await AssertRejectedAsync(client, url, new EdgeDiagnosticRequestDto { TaskId = otherId }, ct);
        var list = await client.GetFromJsonAsync<ApiResult<PagedData<EdgeTaskDto>>>(url, ct);
        Assert.Empty(list!.Data!.rows);
        var receipt = await client.GetFromJsonAsync<ApiResult<EdgeTaskReceiptDto>>($"{url}/{otherId}/Receipt", ct);
        Assert.Equal((int)ApiCode.Success, receipt!.Code);
        Assert.Null(receipt.Data);
        var observations = await client.GetFromJsonAsync<ApiResult<List<HealthObservationDto>>>(
            $"/api/Edge/{gatewayId}/HealthObservations?taskId={otherId}", ct);
        Assert.Empty(observations!.Data!);
    }

    /// <summary>拒绝诊断请求时禁止返回已有任务的载荷。</summary>
    private static async Task AssertRejectedAsync(HttpClient client, string url, EdgeDiagnosticRequestDto request, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(url, request, ct);
        var rejected = await ReadApiResultAsync<EdgeTaskRequestDto>(response, ct);
        Assert.Equal((int)ApiCode.InValidData, rejected.Code);
        Assert.Null(rejected.Data);
    }

    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} for {response.RequestMessage?.Method}");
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
