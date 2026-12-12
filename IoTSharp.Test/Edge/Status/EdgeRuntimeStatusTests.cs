#nullable enable

using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Edge.Status;

/// <summary>
/// 验证 Edge 运行状态读取会根据 Gateway 超时窗口识别过期心跳。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class EdgeRuntimeStatusTests(AppFixture fixture)
{
    /// <summary>
    /// 运行时最后状态仍为 Running 时，超过 Gateway 超时窗口后只读状态应为 Offline。
    /// </summary>
    [Fact(Timeout = 60000)]
    public async Task RuntimeStatus_ReportsOfflineAfterHeartbeatTimeout()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var client = fixture.CreateClient();
        var created = await fixture.CreateDeviceAsync(client, $"edge-timeout-{Guid.NewGuid():N}", DeviceType.Gateway);
        var gatewayId = created.Data!.Id;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var gateway = await db.Device.SingleAsync(item => item.Id == gatewayId, cancellation.Token);
            var staleAt = DateTime.UtcNow.AddSeconds(-gateway.Timeout - 5);
            db.EdgeNodes.Add(new EdgeNode
            {
                Id = gatewayId,
                GatewayId = gatewayId,
                Gateway = gateway,
                Name = gateway.Name,
                RuntimeType = EdgeRuntimeTypes.Gateway,
                RuntimeName = gateway.Name,
                Status = EdgeNodeStatusNames.Running,
                LastHeartbeatDateTime = staleAt,
                LastRegistrationDateTime = staleAt.AddMinutes(-1),
                CreatedAt = staleAt.AddMinutes(-1),
                UpdatedAt = staleAt,
                TenantId = gateway.TenantId,
                CustomerId = gateway.CustomerId
            });
            await db.SaveChangesAsync(cancellation.Token);
        }

        await fixture.AuthorizeClientAsync(client);
        var result = await client.GetFromJsonAsync<ApiResult<EdgeRuntimeStatusDto>>(
            $"/api/Edge/{gatewayId}/RuntimeStatus", cancellation.Token);

        Assert.NotNull(result);
        Assert.Equal((int)ApiCode.Success, result!.Code);
        Assert.NotNull(result.Data);
        Assert.Equal(EdgeNodeStatusNames.Offline, result.Data!.Status);
        Assert.Equal(gatewayId, result.Data.GatewayId);
        Assert.NotNull(result.Data.LastHeartbeatDateTime);
    }
}
