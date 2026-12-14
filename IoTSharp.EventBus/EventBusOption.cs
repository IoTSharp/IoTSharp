using Microsoft.Extensions.DependencyInjection;
using IoTSharp.Contracts;
using IoTSharp.Data;

namespace IoTSharp.EventBus
{
    public class EventBusOption
    {
#pragma warning disable CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
        public AppSettings AppSettings { get; set; }

        public EventBusFramework EventBus => AppSettings.EventBus;



        public string EventBusStore { get; set; }

        public string EventBusMQ { get; set; }
        public IHealthChecksBuilder HealthChecks { get; set; }
        public IServiceCollection services { get; internal set; }

        public delegate Task RunRulesEventHander(Guid devid, object obj, EventType mountType);

        public RunRulesEventHander RunRules = (_, _, _) => Task.CompletedTask;

        /// <summary>SonnetMQ 在遥测存储确认后允许同时执行规则的设备数。默认串行，最大 16。</summary>
        public int TelemetryRuleConcurrency { get; set; } = 1;

        /// <summary>检查当前遥测批次能否省略内置规则查找。</summary>
        public Func<IReadOnlyCollection<PlayloadData>, Task<bool>>? HasNoTelemetryRulesAsync { get; set; }

        /// <summary>可选的逐点回执写入器。默认为空，保持已发布的 5.2.0 遥测写入路径。</summary>
#pragma warning restore CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    }
}
