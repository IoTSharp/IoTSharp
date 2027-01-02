
using System;

namespace IoTSharp.Contracts
{
    public class DeviceAlarmDto
    {
        /// <summary>
        /// 起因设备的名称或者GUID
        /// </summary>
        [System.ComponentModel.DataAnnotations.Required]
        public string? OriginatorName { get; set; }

        /// <summary>
        /// 警告类型
        /// </summary>
        [System.ComponentModel.DataAnnotations.Required]
        public string? AlarmType { get; set; }

        /// <summary>
        /// 警告细节描述
        /// </summary>
        public string? AlarmDetail { get; set; }

        /// <summary>
        /// 严重程度
        /// </summary>
        public ServerityLevel Serverity { get; set; } = ServerityLevel.Indeterminate;


        public Guid warnDataId { get; set; }
    }

    public class CreateAlarmDto : DeviceAlarmDto
    {

        /// <summary>事件总线使用的租户范围。发布端始终从规则或认证设备重写此值。</summary>
        public Guid SourceTenantId { get; set; }
        /// <summary>事件总线使用的客户范围。消费时必须再次校验来源归属。</summary>
        public Guid SourceCustomerId { get; set; }

        public DateTime CreateDateTime { get; set; }
        /// <summary>
        /// 起因设备类型
        /// </summary>
        public OriginatorType OriginatorType { get; set; }
    }

    public class AlarmDto
    {
        public Guid Id { get; set; }

        /// <summary>
        /// 警告类型
        /// </summary>
        public string? AlarmType { get; set; }

        /// <summary>
        /// 警告细节描述
        /// </summary>
        public string? AlarmDetail { get; set; }

        /// <summary>
        /// 警告创建时间
        /// </summary>
        public DateTime AckDateTime { get; set; }

        /// <summary>
        /// 手动清除时间
        /// </summary>
        public DateTime ClearDateTime { get; set; }

        /// <summary>
        /// 警告持续的开始时间
        /// </summary>
        public DateTime StartDateTime { get; set; }

        /// <summary>
        /// 结束时间， 当警告自动或者手动确实得到处理的时间
        /// </summary>
        public DateTime EndDateTime { get; set; }

        /// <summary>
        /// 告警状态
        /// </summary>
        public AlarmStatus AlarmStatus { get; set; }

        /// <summary>
        /// 严重程度
        /// </summary>
        public ServerityLevel Serverity { get; set; }

        /// <summary>
        /// 传播
        /// </summary>
        public bool Propagate { get; set; }

        /// <summary>
        /// 起因对象的Id
        /// </summary>
        public Guid OriginatorId { get; set; }

        /// <summary>
        /// 起因设备类型
        /// </summary>
        public OriginatorType OriginatorType { get; set; }

        public object? Originator { get; set; }
    }


    public class AlarmStatusDto
    {
        public Guid Id { get; set; }

        public AlarmStatus AlarmStatus { get; set; }

    }


}
