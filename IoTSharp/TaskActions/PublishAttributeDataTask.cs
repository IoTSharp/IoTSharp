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
    [DisplayName("属性发布器")]
    [Description("发布属性至队列")]
    public class PublishAttributeDataTask : TaskAction
    {
        private readonly IPublisher _queue;

        public PublishAttributeDataTask(IPublisher queue)
        {
            _queue = queue;
        }

        /// <summary>消息已获发布确认后才允许后续规则继续执行。</summary>
        public override async Task<TaskActionOutput> ExecuteAsync(TaskActionInput param)
        {
            var result = new TaskActionOutput() { DynamicOutput = new { code = ApiCode.Success, msg = "OK" } };
            try
            {
                var msg = new PlayloadData() { MsgBody = JsonNodeParser.ParseNode(param.Input)?.ToDictionary(), DataCatalog = DataCatalog.AttributeData, DataSide = DataSide.ClientSide, DeviceId = param.DeviceId };
                if (msg.DeviceId != Guid.Empty && msg.MsgBody?.Count > 0)
                {
                    await _queue.PublishAttributeData(msg);
                    result.ExecutionStatus = true;
                }
                else
                    throw new InvalidOperationException("设备或上报数据为空。");
            }
            catch (Exception ex)
            {
                result.ExecutionInfo = $"发布未确认 ({ex.GetType().Name})";
                result.DynamicOutput = new { code = ApiCode.Exception, msg = result.ExecutionInfo };
            }
            return result;
        }
    }
}
