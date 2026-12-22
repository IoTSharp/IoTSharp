#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;

namespace IoTSharp.Data;

/// <summary>定义 SonnetMQ 处理链路的固定耗时指标。</summary>
internal static partial class SonnetMqProcessingMetrics
{
    internal const string MeterName = "IoTSharp.SonnetMQ.Processing";
    private static readonly Meter Meter = new(MeterName);
    private static readonly AsyncLocal<bool> InEventStorage = new();
    private static readonly AsyncLocal<bool> InAttributeSaveChanges = new();

    internal static readonly Histogram<double> TelemetryPull = Create("telemetry.pull");
    internal static readonly Histogram<double> TelemetryQueueAge = Create("telemetry.queue_age");
    internal static readonly Histogram<double> AttributeQueueAge = Create("attribute.queue_age");
    private static readonly Counter<long> Deliveries = Meter.CreateCounter<long>("delivery.messages", "{message}");
    private static readonly Counter<long> FieldRejections = Meter.CreateCounter<long>("telemetry.dead_letters", "{message}");
    private static readonly Counter<long> RuleLookupRetries = Meter.CreateCounter<long>("rules.lookup.retries", "{retry}");
    private static readonly Counter<long> RulePrecheck = Meter.CreateCounter<long>("rules.precheck.messages", "{message}");

    /// <summary>按批记录筛选后的分发量、整批跳过量或超时复查量。只接受固定分类，不携带设备和位点。</summary>
    internal static void RecordRulePrecheck(string mode, string reason, int count)
    {
        if (count > 0 && RulePrecheck.Enabled)
            RulePrecheck.Add(count, new KeyValuePair<string, object?>("mode", mode),
                new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>只读规则查询重试不计入队列重投和正常完成量。</summary>
    internal static void RecordRuleLookupRetry() => RuleLookupRetries.Add(1);

    /// <summary>仅使用固定订阅类型和处理结果，避免设备或位点成为高基数标签。</summary>
    internal static void RecordDelivery(string kind, string outcome, long count)
    {
        if (count > 0 && Deliveries.Enabled)
            Deliveries.Add(count, new KeyValuePair<string, object?>("kind", kind),
                new KeyValuePair<string, object?>("outcome", outcome));
    }

    /// <summary>只统计原生死信成功隔离的字段拒绝，禁止把设备或原始字段名写入标签。</summary>
    internal static void RecordFieldRejection(string kind, string reason)
    {
        var category = reason switch
        {
            "missing_value" or "empty_point" => "missing_value",
            "invalid_point" or "point_rejected" => "server_rejected",
            _ when reason.StartsWith("type_mismatch:", StringComparison.Ordinal) => "type_mismatch",
            _ => "other_field"
        };
        FieldRejections.Add(1, new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("reason", category));
    }
    internal static readonly Histogram<double> TelemetryBatchDispatch = Create("telemetry.batch.dispatch");
    internal static readonly Histogram<double> TelemetryBatchDecode = Create("telemetry.batch.decode");
    internal static readonly Histogram<double> TelemetrySingleDispatch = Create("telemetry.single.dispatch");
    internal static readonly Histogram<double> TelemetryAck = Create("telemetry.ack");
    private static readonly Histogram<double> InboxRead = Create("telemetry.inbox.read");
    private static readonly Histogram<double> InboxIngest = Create("telemetry.inbox.ingest");
    private static readonly Histogram<double> InboxRegister = Create("telemetry.inbox.register");
    private static readonly Histogram<double> InboxResult = Create("telemetry.inbox.result");
    private static readonly Histogram<double> InboxDecide = Create("telemetry.inbox.decide");
    private static readonly Histogram<double> InboxVerify = Create("telemetry.inbox.verify");
    private static readonly Histogram<double> InboxDecideAck = Create("telemetry.inbox.decide_ack");
    private static readonly Histogram<double> InboxAck = Create("telemetry.inbox.ack");
    private static readonly Counter<long> TelemetryPoints = Meter.CreateCounter<long>("telemetry.points", "{point}");
    private static readonly Counter<long> TelemetryFields = Meter.CreateCounter<long>("telemetry.fields", "{field}");

    /// <summary>单次原生收件箱往返，包含响应读取和验证。与批次阶段重叠，不能叠加。</summary>
    internal static Duration MeasureInbox(string action) => Measure(action switch
    {
        "read" => InboxRead,
        "ingest" => InboxIngest,
        "register" => InboxRegister,
        "result" => InboxResult,
        "decide" => InboxDecide,
        "verify" => InboxVerify,
        "decide_ack" => InboxDecideAck,
        "ack" => InboxAck,
        _ => null
    });

    /// <summary>逐点回执观察量包含重投。只有位点确认才是实际消费进度。</summary>
    internal static void RecordReceiptPoints(string outcome, int count)
    {
        if (count > 0 && TelemetryPoints.Enabled)
            TelemetryPoints.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
    }

    /// <summary>编码的有效业务字段数，不含系统摄取键或被过滤的空值。</summary>
    internal static void RecordTelemetryFields(int count)
    {
        if (count > 0 && TelemetryFields.Enabled)
            TelemetryFields.Add(count);
    }
    internal static readonly Histogram<double> TelemetryStore = Create("telemetry.store");
    internal static readonly Histogram<double> ReceiptTenant = Create("telemetry.receipt.tenant");
    internal static readonly Histogram<double> ReceiptEncode = Create("telemetry.receipt.encode");
    internal static readonly Histogram<double> ReceiptRegister = Create("telemetry.receipt.register");
    internal static readonly Histogram<double> ReceiptPost = Create("telemetry.receipt.post");
    internal static readonly Histogram<double> ReceiptQuery = Create("telemetry.receipt.query");
    internal static readonly Histogram<double> ReceiptRecord = Create("telemetry.receipt.record");
    internal static readonly Histogram<double> ReceiptNoRules = Create("telemetry.receipt.no_rules");
    internal static readonly Histogram<double> ReceiptCompact = Create("telemetry.receipt.compact");
    internal static readonly Histogram<double> TelemetrySchema = Create("telemetry.schema");
    internal static readonly Histogram<double> TelemetrySql = Create("telemetry.sql");
    internal static readonly Histogram<double> TelemetryRuleCheck = Create("telemetry.rule.check");
    internal static readonly Histogram<double> TelemetryRules = Create("telemetry.rules");
    internal static readonly Histogram<double> AttributePull = Create("attribute.pull");
    internal static readonly Histogram<double> AttributeDispatch = Create("attribute.dispatch");
    internal static readonly Histogram<double> AttributeAck = Create("attribute.ack");
    internal static readonly Histogram<double> AttributeDeviceLookup = Create("attribute.device.lookup");
    internal static readonly Histogram<double> AttributePrepare = Create("attribute.prepare");
    internal static readonly Histogram<double> AttributeBatchSave = Create("attribute.batch.save");
    internal static readonly Histogram<double> AttributePreRead = Create("attribute.pre_read");
    internal static readonly Histogram<double> AttributeSaveChanges = Create("attribute.save_changes");
    internal static readonly Histogram<double> AttributeSaveCommand = Create("attribute.save.command");
    internal static readonly Histogram<double> AttributeTransactionCommit = Create("attribute.transaction.commit");
    internal static readonly Histogram<double> AttributeRules = Create("attribute.rules");

    private static Histogram<double> Create(string name) => Meter.CreateHistogram<double>(name, "ms");

    /// <summary>计时至作用域退出，包括失败的调用。</summary>
    internal static Duration Measure(Histogram<double>? stage) => stage?.Enabled == true ? new Duration(stage) : default;

    /// <summary>在异步调用中标记事件存储入口，区分共享存储接口的后台和 API 调用。</summary>
    internal static StorageScope BeginStorage(Histogram<double>? stage) => stage?.Enabled == true ? new StorageScope(InEventStorage) : default;

    /// <summary>仅记录当前事件存储调用中的嵌套阶段。</summary>
    internal static Duration MeasureStorage(Histogram<double> stage) => stage.Enabled && InEventStorage.Value ? new Duration(stage) : default;

    /// <summary>标记当前属性 SaveChanges 中发生的 SQL 命令和提交。</summary>
    internal static StorageScope BeginAttributeSaveChanges() => (AttributeSaveCommand.Enabled || AttributeTransactionCommit.Enabled) && InEventStorage.Value
        ? new StorageScope(InAttributeSaveChanges)
        : default;

    internal static bool IsSavingAttribute => InAttributeSaveChanges.Value;

    internal readonly struct Duration : IDisposable
    {
        private readonly Histogram<double> _stage;
        private readonly long _started;

        internal Duration(Histogram<double> stage)
        {
            _stage = stage;
            _started = Stopwatch.GetTimestamp();
        }

        public void Dispose() => _stage?.Record(Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
    }

    internal readonly struct StorageScope : IDisposable
    {
        private readonly AsyncLocal<bool> _scope;
        private readonly bool _previous;

        internal StorageScope(AsyncLocal<bool> scope)
        {
            _scope = scope;
            _previous = scope.Value;
            scope.Value = true;
        }

        public void Dispose()
        {
            if (_scope is not null)
            {
                _scope.Value = _previous;
            }
        }
    }
}
