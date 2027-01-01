using IoTSharp.Contracts;
using System;
using System.Collections.Generic;

namespace IoTSharp.Dtos
{
    /// <summary>
    /// 管理端创建 Edge 健康探测任务的请求。
    /// </summary>
    public sealed class EdgeDiagnosticRequestDto
    {
        /// <summary>
        /// 客户端请求的探测类型。当前只支持 health，并映射到 EdgeTaskType.HealthProbe。
        /// </summary>
        public string Probe { get; set; } = "health";

        /// <summary>
        /// 可选的幂等任务 ID。为空时由平台生成。
        /// </summary>
        public Guid? TaskId { get; set; }

        /// <summary>
        /// 任务过期时间。过期后执行端拉取不到该任务。
        /// </summary>
        public DateTime? ExpireAt { get; set; }

        /// <summary>
        /// 诊断参数。只承载有界、非敏感的探测选项。
        /// </summary>
        public Dictionary<string, object> Parameters { get; set; } = [];

        /// <summary>
        /// 诊断元数据。平台会写入 diagnosticSource 以标识创建入口。
        /// </summary>
        public Dictionary<string, string> Metadata { get; set; } = [];
    }
}
