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

        private static readonly RunRulesEventHander DefaultHandler = (_, _, _) => Task.CompletedTask;
        public RunRulesEventHander RunRules = DefaultHandler;

        /// <summary>仅替换原内置处理器的回执调用。其他处理器沿用原委托和顺序。</summary>
        internal (RunRulesEventHander Handler, Func<TelemetryRuleSource, object, EventType, Task> Dispatch)? ReceiptRules { get; set; }

        /// <summary>在取得规则执行权前检查处理器，并为对象和数组事件固定同一条消息的处理器列表。</summary>
        internal RunRulesEventHander BindReceiptRules(TelemetryRuleSource source)
        {
            var pipeline = RunRules;
            if (pipeline == null || pipeline == DefaultHandler)
                throw new InvalidOperationException("遥测规则处理器尚未就绪，不能登记执行完成。");
            var receipt = ReceiptRules;
            return async (deviceId, data, kind) =>
            {
                if (deviceId != source.DeviceId)
                    throw new InvalidOperationException("规则设备与遥测回执身份不匹配。");
                foreach (var handler in Delegate.EnumerateInvocationList(pipeline))
                {
                    if (receipt is { } builtin && handler == builtin.Handler)
                        await builtin.Dispatch(source, data, kind);
                    else
                        await handler(deviceId, data, kind);
                }
            };
        }

        /// <summary>SonnetMQ 在遥测存储确认后允许同时执行规则的设备数。默认串行，最大 16。</summary>
        public int TelemetryRuleConcurrency { get; set; } = 1;

        /// <summary>检查当前遥测批次能否省略内置规则查找。</summary>
        public Func<IReadOnlyCollection<PlayloadData>, Task<bool>>? HasNoTelemetryRulesAsync { get; set; }

        /// <summary>普通分发使用的批内筛选。启动对账仍只接受整批无规则的判断。</summary>
        internal Func<IReadOnlyCollection<PlayloadData>, Task<IReadOnlyCollection<PlayloadData>>>? SelectTelemetryRuleMessagesAsync { get; private set; }

        /// <summary>仅适用于仍使用原内置处理器的有序属性订阅。</summary>
        internal Func<IReadOnlyCollection<PlayloadData>, Task<bool>>? HasNoAttributeRulesAsync { get; private set; }

        /// <summary>仅为内置规则处理器注册预查。自定义处理器不受数据库绑定约束，不能套用此筛选。</summary>
        /// <param name="handler">宿主即将追加的内置处理器。</param>
        /// <param name="noRules">启动对账所需的严格空绑定检查。</param>
        /// <param name="select">返回需要按原顺序分发的消息和诊断原因。</param>
        /// <param name="attributes">可选的属性事件独立核验，未配置时逐条分发。</param>
        internal void ConfigureTelemetryRuleCheck(RunRulesEventHander handler,
            Func<IReadOnlyCollection<PlayloadData>, Task<bool>> noRules,
            Func<IReadOnlyCollection<PlayloadData>, Task<(IReadOnlyCollection<PlayloadData> Messages, string Reason)>> select,
            Func<IReadOnlyCollection<PlayloadData>, Task<bool>>? attributes = null)
        {
            if (RunRules != DefaultHandler || HasNoTelemetryRulesAsync != null)
                return;

            var pipeline = DefaultHandler + handler;
            if (attributes != null)
                HasNoAttributeRulesAsync = async messages => RunRules == pipeline
                    && await attributes(messages) && RunRules == pipeline;
            Func<IReadOnlyCollection<PlayloadData>, Task<bool>> check = async messages => RunRules == pipeline
                && await noRules(messages) && RunRules == pipeline;
            HasNoTelemetryRulesAsync = check;
            SelectTelemetryRuleMessagesAsync = async messages =>
            {
                if (RunRules == pipeline && HasNoTelemetryRulesAsync == check)
                {
                    var (selected, reason) = await select(messages);
                    if (RunRules == pipeline && HasNoTelemetryRulesAsync == check)
                    {
                        var mode = selected.Count == 0 ? "skip" : selected.Count == messages.Count ? "all" : "partial";
                        SonnetMqProcessingMetrics.RecordRulePrecheck(mode, reason, selected.Count == 0 ? messages.Count : selected.Count);
                        return selected;
                    }
                }
                SonnetMqProcessingMetrics.RecordRulePrecheck("all", "pipeline_changed", messages.Count);
                return messages;
            };
        }

#pragma warning restore CS8618 // 在退出构造函数时，不可为 null 的字段必须包含非 null 值。请考虑声明为可以为 null。
    }
}
