using System;
using System.Linq;
using System.Text.Json;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;

namespace IoTSharp.Services;

/// <summary>统一健康探测任务和观测的可见范围，避免按网关读取时混入其他归属的历史数据。</summary>
internal static class EdgeHealthProbePolicy
{
    /// <summary>只查询当前授权范围内仍有效的网关运行时任务。</summary>
    internal static IQueryable<EdgeTask> Tasks(ApplicationDbContext db, Guid gatewayId, Guid? tenantId, Guid? customerId)
        => db.EdgeTasks.AsNoTracking().Where(task => task.GatewayId == gatewayId && !task.Deleted
            && task.TenantId == tenantId && task.CustomerId == customerId
            && task.TaskType == EdgeTaskType.HealthProbe
            && (task.TargetType == EdgeTaskTargetType.EdgeNode || task.TargetType == EdgeTaskTargetType.GatewayRuntime));

    /// <summary>任务和回执必须同时属于授权范围。指定任务时在排序和截断前过滤。</summary>
    internal static IQueryable<EdgeTaskReceipt> Receipts(ApplicationDbContext db, Guid gatewayId,
        Guid? tenantId, Guid? customerId, Guid? taskId)
    {
        var tasks = Tasks(db, gatewayId, tenantId, customerId);
        var receipts = db.EdgeTaskReceipts.AsNoTracking().Where(receipt => !receipt.Deleted
            && receipt.GatewayId == gatewayId && receipt.TenantId == tenantId && receipt.CustomerId == customerId
            && receipt.ReceivedAt != default && receipt.Id != Guid.Empty);
        if (taskId.HasValue)
        {
            receipts = receipts.Where(receipt => receipt.TaskId == taskId.Value);
        }

        return receipts.Join(tasks, receipt => receipt.TaskId, task => task.Id, (receipt, task) => receipt);
    }

    /// <summary>仅允许同一运行时、同一诊断内容重放。平台创建时间不参与比较。</summary>
    internal static bool MatchesRequest(EdgeTask task, EdgeTaskRequestDto original, EdgeTaskRequestDto request, Guid? nodeId)
        => task.EdgeNodeId == nodeId && task.TargetType == request.Address.TargetType
            && task.TargetKey == request.Address.TargetKey && task.RuntimeType == request.Address.RuntimeType
            && task.InstanceId == request.Address.InstanceId && original?.Address != null
            && original.TaskId == request.TaskId && original.TaskType == EdgeTaskType.HealthProbe
            && original.ContractVersion == request.ContractVersion && original.ExpireAt == request.ExpireAt
            && original.Address.DeviceId == request.Address.DeviceId && original.Address.TargetType == task.TargetType
            && original.Address.TargetKey == task.TargetKey && original.Address.RuntimeType == task.RuntimeType
            && original.Address.InstanceId == task.InstanceId && string.IsNullOrEmpty(original.Address.AccessToken)
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original.Parameters), JsonSerializer.SerializeToElement(request.Parameters))
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original.Metadata), JsonSerializer.SerializeToElement(request.Metadata));
}
