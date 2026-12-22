using SonnetDB.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;

namespace IoTSharp.Storage;

/// <summary>在 SonnetMQ 消费范围内保留存储写入保护结果及已写入前缀。</summary>
internal static class SonnetDbWriteRecovery
{
    internal const string Required = "sql_write_recovery_required";
    internal const string Partial = "sql_write_recovery_required_partial";
    internal const string TelemetryStoragePartial = "sql_write_recovery_required_telemetry_storage";
    internal const string TelemetryRulesRejected = "sql_write_recovery_required_telemetry_rules";
    private static readonly AsyncLocal<bool> Enabled = new();
    private static readonly AsyncLocal<CancellationToken> StopDispatch = new();

    internal static Scope Enable(CancellationToken cancellationToken = default) => new(Enabled.Value, cancellationToken);
    internal static CancellationToken DispatchToken => StopDispatch.Value;

    internal static bool IsEnabled => Enabled.Value;

    internal static bool ShouldPropagate(Exception exception)
        => Enabled.Value && Classify(exception) != Outcome.None;

    internal static bool WasRejected(Exception exception)
        => Enabled.Value && Classify(exception) == Outcome.Rejected;

    internal static bool IsTelemetryRulesRejected(Exception exception)
        => FindServerException(exception)?.Error == TelemetryRulesRejected;

    internal static bool IsTelemetryStoragePartial(Exception exception)
        => FindServerException(exception)?.Error == TelemetryStoragePartial;

    /// <summary>
    /// 仅用于属性水位的显式可串行化事务提交。该错误在服务端读集版本检查时产生，
    /// 整批尚未持久化。禁止通过消息文本、嵌套异常或其他 HTTP 状态推断回滚。
    /// </summary>
    internal static bool IsRejectedAttributeCommit(Exception error)
        => IsEnabled && error is SndbServerException
        {
            StatusCode: HttpStatusCode.BadRequest,
            Error: "table_serialization_conflict"
        };

    /// <summary>
    /// 仅供队列属性保存使用。SonnetDB 的 503 transaction_limit 只在创建事务会话失败时返回。
    /// 保留当前 EF 跟踪集合及自动事务，不重新准备属性、不调用规则。最多尝试 24 次，共用 150 秒期限。
    /// </summary>
    internal static async Task<int> SaveQueuedAttributesAsync(
        Func<CancellationToken, Task<int>> save, ILogger logger, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limit = TimeSpan.FromSeconds(150);
        deadline.CancelAfter(limit);
        var started = Stopwatch.GetTimestamp();
        const int maxAttempts = 24;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try
            {
                return await save(deadline.Token);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsEnabled && IsSessionAdmissionDenied(ex))
            {
                var delay = TimeSpan.FromMilliseconds(250 << Math.Min(attempt - 1, 5));
                if (Stopwatch.GetElapsedTime(started) + delay >= limit)
                    throw;
                logger.LogWarning("SonnetMQ 属性事务创建被拒绝 transaction_limit，尝试 {Attempt}，等待 {DelayMs} 毫秒。",
                    attempt, delay.TotalMilliseconds);
                await Task.Delay(delay, deadline.Token);
            }
        }
        throw new InvalidOperationException("属性保存未返回结果。");
    }

    /// <summary>仅拆开明确的单因包装。任何提交未知、已写入或部分成功的外层异常均不能被内层错误覆盖。</summary>
    private static bool IsSessionAdmissionDenied(Exception exception)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            switch (exception)
            {
                case SndbServerException server:
                    return server.StatusCode == HttpStatusCode.ServiceUnavailable && server.Error == "transaction_limit";
                case DbUpdateException { InnerException: { } cause }:
                    exception = cause;
                    break;
                case AggregateException { InnerExceptions.Count: 1 } aggregate:
                    exception = aggregate.InnerExceptions[0];
                    break;
                default:
                    return false;
            }
        }
        return false;
    }

    internal static bool IsTransientDatabaseError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SndbServerException server
                && server.Error is "sql_overloaded" or "sql_admission_timeout")
            {
                return true;
            }
        }

        return false;
    }

    internal static SndbServerException AfterEarlierWrites(Exception exception)
        => new(Partial, "The event may already contain completed storage writes or writes with an unknown outcome.",
            System.Net.HttpStatusCode.OK, exception);

    internal static SndbServerException AfterTelemetryStorageWrites(Exception exception)
        => new(TelemetryStoragePartial,
            "Telemetry storage may have committed a prefix of the queued message batch. Retry through the queue with ingestion-key reconciliation.",
            System.Net.HttpStatusCode.OK,
            exception);

    internal static SndbServerException AfterTelemetryRulesRejected(Exception exception)
        => new(TelemetryRulesRejected,
            "Telemetry storage completed, but the rule stage was rejected. Retry the queue message.",
            System.Net.HttpStatusCode.ServiceUnavailable,
            exception);

    internal static Outcome Classify(Exception exception)
    {
        var server = FindServerException(exception);
        if (server?.Error == Partial || server?.Error == TelemetryStoragePartial)
            return Outcome.Partial;
        if (server?.Error == Required || server?.Error == TelemetryRulesRejected)
            return Outcome.Rejected;
        return Outcome.None;
    }

    private static SndbServerException? FindServerException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is SndbServerException server)
                return server;
        }

        return null;
    }

    internal enum Outcome
    {
        None,
        Rejected,
        Partial,
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly bool _previous;

        private readonly CancellationToken _previousToken;

        internal Scope(bool previous, CancellationToken cancellationToken)
        {
            _previous = previous;
            _previousToken = StopDispatch.Value;
            StopDispatch.Value = cancellationToken;
            Enabled.Value = true;
        }

        public void Dispose()
        {
            StopDispatch.Value = _previousToken;
            Enabled.Value = _previous;
        }
    }
}
