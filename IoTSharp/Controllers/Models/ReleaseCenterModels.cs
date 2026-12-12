using IoTSharp.Contracts;

namespace IoTSharp.Controllers.Models
{
    /// <summary>
    /// Release Center 发布计划查询条件。
    /// </summary>
    public class ReleasePlanQueryDto : QueryDto
    {
        /// <summary>
        /// 发布计划类型。
        /// </summary>
        public ReleasePlanType? PlanType { get; set; }

        /// <summary>
        /// 发布计划状态。
        /// </summary>
        public ReleasePlanStatus? Status { get; set; }
    }

    /// <summary>
    /// 发布计划的灰度批次观测快照。
    /// </summary>
    public sealed class ReleaseBatchObservationDto
    {
        /// <summary>
        /// 灰度批次号，从 1 开始。
        /// </summary>
        public int BatchNo { get; init; }

        /// <summary>
        /// 是否为回滚批次，用于与同编号的常规发布任务保持可追溯区分。
        /// </summary>
        public bool IsRollback { get; init; }

        /// <summary>
        /// 是否为计划当前等待处理的批次。
        /// </summary>
        public bool IsCurrentBatch { get; init; }

        /// <summary>
        /// 批次中的任务总数。
        /// </summary>
        public int TotalTaskCount { get; init; }

        /// <summary>
        /// 尚未完成的任务数。
        /// </summary>
        public int PendingTaskCount { get; init; }

        /// <summary>
        /// 已下发且仍在执行中的任务数。
        /// </summary>
        public int ActiveTaskCount { get; init; }

        /// <summary>
        /// 成功或回滚成功的任务数。
        /// </summary>
        public int SucceededTaskCount { get; init; }

        /// <summary>
        /// 失败、超时、取消或回滚失败的任务数。
        /// </summary>
        public int FailedTaskCount { get; init; }

        /// <summary>
        /// 已产生正式执行任务的数量。
        /// </summary>
        public int DispatchedTaskCount { get; init; }

        /// <summary>
        /// 是否存在尚未完成的任务。
        /// </summary>
        public bool HasPendingTasks { get; init; }

        /// <summary>
        /// 是否存在失败任务。
        /// </summary>
        public bool HasFailures { get; init; }

        /// <summary>
        /// 批次中的所有任务是否已经进入终态。
        /// </summary>
        public bool AllTasksTerminal { get; init; }

        /// <summary>
        /// 最近任务更新时间。
        /// </summary>
        public System.DateTime? LastTaskUpdatedAt { get; init; }

        /// <summary>
        /// 最近执行端回执时间。
        /// </summary>
        public System.DateTime? LastReceiptAt { get; init; }
    }
}
