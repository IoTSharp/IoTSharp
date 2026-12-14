using SonnetDB.Data;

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
