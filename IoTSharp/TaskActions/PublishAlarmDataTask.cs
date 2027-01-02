using IoTSharp.EventBus;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using IoTSharp.TaskActions;
using System;
using System.ComponentModel;
using System.Threading.Tasks;

namespace IoTSharp.TaskActions
{
    [DisplayName("告警数据发布器")]
    [Description("告警数据发布器")]
    public class PublishAlarmDataTask : TaskAction
    {
        private readonly IPublisher _queue;

        public PublishAlarmDataTask(IPublisher queue)
        {
            _queue = queue;
        }

        /// <summary>等待告警发布完成，发布失败时向执行引擎返回失败状态。</summary>
        public override async Task<TaskActionOutput> ExecuteAsync(TaskActionInput param)
        {
            var result = new TaskActionOutput() { DynamicOutput = param.DynamicInput, ExecutionStatus = true, ExecutionInfo = "" };
            try
            {
                if (param.TenantId == Guid.Empty || param.CustomerId == Guid.Empty)
                    throw new UnauthorizedAccessException("规则缺少告警归属。");
                var dto = JsonObjectSerializer.Deserialize<CreateAlarmDto>(param.Input)
                    ?? throw new InvalidOperationException("告警数据为空。");
                dto.SourceTenantId = param.TenantId;
                dto.SourceCustomerId = param.CustomerId;
                await _queue.PublishDeviceAlarm(dto);
            }
            catch (Exception ex)
            {
                result.ExecutionStatus = false;
                result.ExecutionInfo = $"告警发布未确认 ({ex.GetType().Name})";
                result.DynamicOutput = new { DynamicOutput = param.DynamicInput, ExecutionStatus = false, result.ExecutionInfo };
            }
            return result;
        }
    }
}
