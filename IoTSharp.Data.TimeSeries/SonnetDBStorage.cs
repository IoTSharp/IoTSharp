using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Backup;
using SonnetDB.Data;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DataType = IoTSharp.Contracts.DataType;

namespace IoTSharp.Storage
{
    public partial class SonnetDBStorage : IStorage
    {
        private const string DefaultMeasurement = nameof(TelemetryData);
        private const int DefaultSchemaCacheLimit = 4096;
        private const int SchemaLockStripeCount = 64;
        private const int MaxRemoteWriteBatchSize = 128;
        private const int MaxRowsPerInsert = 256;
        private const int GroupingWindowBytes = 1024 * 1024;
        internal const string IngestionKeyField = "__iotsharp_ingestion_key";

        private static readonly HashSet<string> StorageOptionNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Measurement",
            "MeasurementName",
            "MeasurementPrefix",
            "AutoCreate",
            "SchemaCacheLimit",
            "SchemaCacheSize",
            "MaxSchemaCacheSize",
            "RemoteWriteBatchSize",
            "RemoteGroupByDevice"
        };

        private readonly string _connectionString;
        private readonly string _dataSource;
        private readonly SndbProviderMode _providerMode;
        private readonly string _measurementPrefix;
        private readonly bool _autoCreate;
        private readonly int _schemaCacheLimit;
        private readonly int _remoteWriteBatchSize;
        private readonly bool _remoteGroupByDevice;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<string, CachedMeasurementSchema> _schemas = new(StringComparer.Ordinal);
        private readonly object[] _schemaLocks = CreateSchemaLocks();
        private readonly ConcurrentQueue<CachedSchemaEntry> _schemaCacheEntries = new();
        private long _schemaCacheVersion;

        public SonnetDBStorage(ILogger<SonnetDBStorage> logger, IOptions<AppSettings> options)
        {
            _logger = logger;
            var settings = options.Value;
            var connectionString = settings.ConnectionStrings?["TelemetryStorage"]
                                   ?? throw new InvalidOperationException("ConnectionStrings:TelemetryStorage is required for SonnetDB.");

            var storageOptions = ParseStorageOptions(connectionString);
            _connectionString = storageOptions.ConnectionString;
            _dataSource = storageOptions.DataSource;
            _providerMode = storageOptions.ProviderMode;
            _measurementPrefix = storageOptions.MeasurementPrefix;
            _autoCreate = storageOptions.AutoCreate;
            _schemaCacheLimit = storageOptions.SchemaCacheLimit;
            _remoteWriteBatchSize = storageOptions.RemoteWriteBatchSize;
            _remoteGroupByDevice = storageOptions.RemoteGroupByDevice;

            SndbResourceInitializer.EnsureDatabase(_connectionString, "时序数据库");
        }

        public Task<bool> CheckTelemetryStorage()
        {
            try
            {
                using var connection = OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText = "SHOW MEASUREMENTS";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                }

                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SonnetDB telemetry storage check failed: {Message}", ex.Message);
                return Task.FromResult(false);
            }
        }

        public Task<List<TelemetryDataDto>> GetTelemetryLatest(Guid deviceId)
        {
            return Task.FromResult(GetTelemetryLatestCore(deviceId, Array.Empty<string>()));
        }

        public Task<List<TelemetryDataDto>> GetTelemetryLatest(Guid deviceId, string keys)
        {
            return Task.FromResult(GetTelemetryLatestCore(deviceId, SplitKeys(keys)));
        }

        public Task<List<TelemetryDataDto>> LoadTelemetryAsync(Guid deviceId, string keys, DateTime begin, DateTime end, TimeSpan every, Aggregate aggregate)
        {
            using var connection = OpenConnection();
            var measurement = GetMeasurement(deviceId);
            var fields = ResolveFields(connection, measurement, SplitKeys(keys));
            if (fields.Count == 0)
            {
                return Task.FromResult(new List<TelemetryDataDto>());
            }

            if (TryQueryAggregateTelemetry(connection, measurement, fields, begin, end, every, aggregate, out var aggregateData))
            {
                return Task.FromResult(aggregateData);
            }

            var data = QueryTelemetry(connection, measurement, fields, begin, end);
            return Task.FromResult(AggregateDataHelpers.AggregateData(data, begin, end, every, aggregate));
        }

        public Task<(bool result, List<TelemetryData> telemetries)> StoreTelemetryAsync(PlayloadData msg)
        {
            var telemetries = ToTelemetryData(msg);
            if (telemetries.Count == 0 && !ShouldWriteMarkerOnly(msg))
            {
                return Task.FromResult((true, telemetries));
            }

            var written = 0;
            try
            {
                using var connection = OpenConnection();
                var measurement = GetMeasurement(msg.DeviceId);
                var writableTelemetries = AddIngestionMarker(msg, telemetries);
                var schema = EnsureMeasurement(connection, measurement, writableTelemetries);
                if (schema == null)
                {
                    return Task.FromResult((false, telemetries));
                }

                if (msg.IsRecoveryReplay && HasPersistedIngestionKey(connection, measurement, schema, msg))
                {
                    msg.StorageAlreadyCommitted = true;
                    return Task.FromResult((true, telemetries));
                }

                var writable = ResolveWritableFields(measurement, schema, writableTelemetries, out var skipped, out var schemaChanged, out _);
                RejectSkippedQueueValues(skipped);
                if (writable.Count == 0)
                {
                    _logger.LogWarning("SonnetDB measurement {Measurement} has no writable telemetry fields for device {DeviceId}.", measurement, msg.DeviceId);
                    return Task.FromResult((false, telemetries));
                }

                written = InsertTelemetry(connection, measurement, msg.ts, writable);
                if (schemaChanged && written == 1)
                {
                    RefreshSchema(connection, measurement);
                }

                return Task.FromResult((written == 1 && skipped == 0, telemetries));
            }
            catch (Exception ex) when (SonnetDbWriteRecovery.IsEnabled && written > 0
                                       && SonnetDbWriteRecovery.Classify(ex) != SonnetDbWriteRecovery.Outcome.Partial)
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
            catch (Exception ex) when (!SonnetDbWriteRecovery.ShouldPropagate(ex))
            {
                _logger.LogError(ex, "{DeviceId} SonnetDB telemetry write failed: {Message} {InnerMessage}", msg.DeviceId, ex.Message, ex.InnerException?.Message);
                return Task.FromResult((false, telemetries));
            }
        }

        /// <summary>默认合并连续同列记录。受保护的主队列可按设备合并，保留每台设备的原始顺序和时间戳。</summary>
        /// <param name="messages">按入队位点排列的遥测。</param>
        /// <returns>批次计数以及明确写入成功的行数。</returns>
        public Task<SonnetDbTelemetryBatchWriteReport> StoreTelemetryBatchAsync(IEnumerable<PlayloadData> messages)
            => StoreTelemetryBatchCoreAsync(messages, null);

        /// <summary>删除调用方已经核验归属的设备历史，设备 ID 与测量名称一一对应。</summary>
        public async Task RemoveDeviceHistoryAsync(Guid deviceId, CancellationToken cancellationToken)
        {
            if (deviceId == Guid.Empty) throw new ArgumentException("Device ID is required.", nameof(deviceId));
            var measurement = GetMeasurement(deviceId);
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP MEASUREMENT IF EXISTS " + QuoteIdentifier(measurement);
            await command.ExecuteNonQueryAsync(cancellationToken);
            _schemas.TryRemove(measurement, out _);
        }

        /// <summary>按实际写入条件判定分组。单条恢复或缺键消息会令整个输入保留原顺序。</summary>
        private string GroupingReason(IEnumerable<PlayloadData> messages, bool remote)
        {
            if (!remote) return "embedded";
            if (!_remoteGroupByDevice) return "disabled";
            if (!_autoCreate) return "auto_create_off";
            if (!SonnetDbWriteRecovery.IsEnabled) return "unprotected";
            if (_remoteWriteBatchSize <= 1) return "single";
            if (messages is not IReadOnlyList<PlayloadData> ordered) return "not_list";
            if (ordered.Count is 0 or > 1000) return "size";
            for (int i = 0; i < ordered.Count; i++)
            {
                var message = ordered[i];
                if (message.IsRecoveryReplay) return "replay";
                if (string.IsNullOrWhiteSpace(message.IngestionKey)) return "missing_key";
            }
            return "grouped";
        }

        /// <summary>依次提交兼容的语句组，收齐数据库响应后才继续处理后续消息。</summary>
        private async Task<SonnetDbTelemetryBatchWriteReport> StoreTelemetryBatchCoreAsync(
            IEnumerable<PlayloadData> messages, List<TelemetryData>? collected)
        {
            ArgumentNullException.ThrowIfNull(messages);

            var totalMessages = 0;
            var totalGroups = 0;
            var totalTelemetryValues = 0;
            var skippedTelemetryValues = 0;
            var progress = new BatchWriteProgress();
            var complete = false;

            try
            {
                using var connection = OpenConnection();
                var remote = connection.ProviderMode == SndbProviderMode.Remote;
                var statementLimit = remote ? _remoteWriteBatchSize : 1;
                var pending = new List<BatchWriteGroup>(statementLimit);
                // 只在同一待提交窗口里合并同设备最后一组。必须能按摄取键对账，恢复主题保留原有批处理。
                var reason = GroupingReason(messages, remote);
                var diagnostics = progress.Diagnostics = SonnetDbWriteWindow.BeginBatch(_remoteGroupByDevice, _autoCreate, statementLimit, reason);
                var byDevice = reason == "grouped" ? new Dictionary<Guid, BatchWriteGroup>(statementLimit) : null;
                long pendingBytes = 0;
                foreach (var message in messages)
                {
                    totalMessages++;
                    diagnostics?.Observe(message.DeviceId);
                    var telemetries = ToTelemetryData(message);
                    collected?.AddRange(telemetries);
                    totalTelemetryValues += telemetries.Count;
                    if (telemetries.Count == 0 && !ShouldWriteMarkerOnly(message))
                    {
                        continue;
                    }

                    if (SonnetDbWriteRecovery.IsEnabled && message.MsgBody.ContainsKey(IngestionKeyField))
                    {
                        // 设备不能借自动建列改变摄取标记的类型或冒充已写入的消息。
                        await FlushPendingAsync().ConfigureAwait(false);
                        throw new TelemetryFieldConflictException(totalMessages - 1, message.DeviceId, IngestionKeyField, "reserved_field");
                    }
                    var measurement = GetMeasurement(message.DeviceId);
                    var writableTelemetries = AddIngestionMarker(message, telemetries);
                    var schema = EnsureMeasurement(connection, measurement, writableTelemetries);
                    if (schema == null)
                    {
                        if (SonnetDbWriteRecovery.IsEnabled && telemetries.FirstOrDefault(t => IsReservedColumnName(t.KeyName)) is { } reserved)
                        {
                            await FlushPendingAsync().ConfigureAwait(false);
                            throw new TelemetryFieldConflictException(totalMessages - 1, message.DeviceId, reserved.KeyName, "reserved_field");
                        }
                        skippedTelemetryValues += telemetries.Count;
                        RejectSkippedQueueValues(telemetries.Count);
                        continue;
                    }

                    if (message.IsRecoveryReplay && HasPersistedIngestionKey(connection, measurement, schema, message))
                    {
                        message.StorageAlreadyCommitted = true;
                        continue;
                    }

                    var writable = ResolveWritableFields(measurement, schema, writableTelemetries, out var skipped, out var schemaChanged,
                        out var conflict, verifyNewAlias: SonnetDbWriteRecovery.IsEnabled);
                    if (SonnetDbWriteRecovery.IsEnabled && conflict is { VerifySchema: true })
                    {
                        // 缓存可能落后于其他写入者，不能据此隔离一条本可写入的消息。
                        var current = TryLoadSchema(connection, measurement, bypassCache: true)
                            ?? throw new InvalidOperationException($"Cannot verify telemetry schema for '{measurement}'.");
                        writable = ResolveWritableFields(measurement, current, writableTelemetries, out skipped, out schemaChanged, out conflict);
                    }
                    if (SonnetDbWriteRecovery.IsEnabled && conflict is { } error)
                    {
                        // 前缀提交失败或结果未知时让存储异常优先传播，不能跳过尚未确认的消息。
                        await FlushPendingAsync().ConfigureAwait(false);
                        throw new TelemetryFieldConflictException(totalMessages - 1, message.DeviceId, error.Name, error.Reason);
                    }
                    skippedTelemetryValues += skipped;
                    RejectSkippedQueueValues(skipped);
                    if (writable.Count == 0)
                    {
                        continue;
                    }

                    writable.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Field.Name, right.Field.Name));
                    var group = byDevice != null ? byDevice.GetValueOrDefault(message.DeviceId)
                        : pending.Count == 0 ? null : pending[^1];
                    var append = !schemaChanged && group != null && group.CanAppend(measurement, writable);
                    if (diagnostics != null)
                    {
                        if (schemaChanged)
                            diagnostics.SchemaChanges++;
                        else if (!append && group?.Measurement == measurement)
                        {
                            if (group.Rows.Count >= MaxRowsPerInsert) diagnostics.RowSplits++;
                            else diagnostics.ColumnChanges++;
                        }
                    }
                    long rowBytes = 0;
                    if (byDevice != null)
                    {
                        rowBytes = EstimateStatementBytes(measurement, writable, append);
                        if (pendingBytes + rowBytes > GroupingWindowBytes)
                        {
                            if (diagnostics != null && pending.Count > 0) diagnostics.ByteSplits++;
                            await FlushPendingAsync().ConfigureAwait(false);
                            // 切窗后首行必须重新计入列名，不能沿用上个窗口的语句组。
                            if (append)
                                rowBytes = EstimateStatementBytes(measurement, writable, false);
                            append = false;
                        }
                    }
                    if (!append)
                    {
                        if (schemaChanged || (byDevice == null && pending.Count == statementLimit))
                        {
                            await FlushPendingAsync().ConfigureAwait(false);
                        }
                        group = new BatchWriteGroup(measurement, writable);
                        pending.Add(group);
                        if (byDevice != null)
                            byDevice[message.DeviceId] = group;
                        totalGroups++;
                    }

                    var values = new object[writable.Count];
                    for (var index = 0; index < writable.Count; index++)
                    {
                        values[index] = writable[index].Value;
                    }
                    group!.Rows.Add(new BatchWriteRow(message.ts, values));
                    if (append && diagnostics != null) diagnostics.Appends++;
                    pendingBytes += rowBytes;

                    if (schemaChanged)
                    {
                        // 先确认列创建或类型提升，再为后续消息解析字段。
                        await FlushPendingAsync().ConfigureAwait(false);
                        RefreshSchema(connection, measurement);
                    }
                }

                await FlushPendingAsync().ConfigureAwait(false);

                complete = true;
                return new SonnetDbTelemetryBatchWriteReport(
                    totalMessages,
                    totalGroups,
                    progress.WrittenRows,
                    totalTelemetryValues,
                    skippedTelemetryValues,
                    true);

                async ValueTask FlushPendingAsync()
                {
                    if (pending.Count == 0)
                        return;

                    // 分组观察范围可覆盖整批 1000 行，单个远程请求仍服从语句上限。
                    // 任一请求结果未知，后续请求不再发出，整批按摄取键对账。
                    if (pending.Count <= statementLimit)
                        await InsertTelemetryGroupsAsync(connection, pending, progress).ConfigureAwait(false);
                    else
                    {
                        for (int first = 0; first < pending.Count; first += statementLimit)
                        {
                            SonnetDbWriteRecovery.DispatchToken.ThrowIfCancellationRequested();
                            var slice = pending.GetRange(first, Math.Min(statementLimit, pending.Count - first));
                            await InsertTelemetryGroupsAsync(connection, slice, progress).ConfigureAwait(false);
                        }
                    }
                    pending.Clear();
                    byDevice?.Clear();
                    pendingBytes = 0;
                }
            }
            catch (TelemetryFieldConflictException)
            {
                throw;
            }
            catch (Exception ex) when (SonnetDbWriteRecovery.IsEnabled && progress.WrittenRows > 0
                                       && SonnetDbWriteRecovery.Classify(ex) != SonnetDbWriteRecovery.Outcome.Partial)
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
            catch (Exception ex) when (!SonnetDbWriteRecovery.ShouldPropagate(ex))
            {
                _logger.LogError(ex, "SonnetDB telemetry batch write failed: {Message} {InnerMessage}", ex.Message, ex.InnerException?.Message);
                return new SonnetDbTelemetryBatchWriteReport(
                    totalMessages,
                    totalGroups,
                    progress.WrittenRows,
                    totalTelemetryValues,
                    skippedTelemetryValues,
                    false);
            }
            finally
            {
                progress.Diagnostics?.Complete(totalMessages, totalGroups, progress.WrittenRows, complete);
            }
        }

        async Task<TelemetryBatchStoreResult> IStorage.StoreTelemetryBatchAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            var telemetries = new List<TelemetryData>();
            var report = await StoreTelemetryBatchCoreAsync(messages, telemetries).ConfigureAwait(false);
            if (report.MessageCount != messages.Count)
            {
                telemetries = messages.SelectMany(ToTelemetryData).ToList();
            }
            return new TelemetryBatchStoreResult(report.IsComplete, telemetries, messages.Count);
        }

        /// <summary>
        /// 通过 SonnetDB 一致性备份服务创建嵌入式遥测数据库备份。
        /// </summary>
        /// <param name="destinationDirectory">备份目标目录。</param>
        /// <param name="overwrite">是否允许复用已存在的空目录。</param>
        /// <param name="includeFullTextIndexes">是否包含可派生的全文索引文件。</param>
        /// <returns>平台侧备份结果摘要。</returns>
        public SonnetDbTelemetryBackupReport CreateBackup(string destinationDirectory, bool overwrite = false, bool includeFullTextIndexes = false)
        {
            EnsureEmbeddedOperation(nameof(CreateBackup));
            using var connection = OpenConnection();
            var database = connection.UnderlyingTsdb
                ?? throw new InvalidOperationException("SonnetDB embedded connection did not expose the underlying database.");
            var manifest = new BackupService().Create(database, new BackupCreateOptions
            {
                DestinationDirectory = destinationDirectory,
                Overwrite = overwrite,
                IncludeFullTextIndexes = includeFullTextIndexes
            });
            return ToBackupReport(manifest);
        }

        /// <summary>
        /// 使用 SonnetDB 备份服务校验 manifest、文件大小和校验和。
        /// </summary>
        /// <param name="backupDirectory">备份目录。</param>
        /// <returns>平台侧校验结果。</returns>
        public SonnetDbTelemetryBackupVerificationReport VerifyBackup(string backupDirectory)
        {
            var result = new BackupService().Verify(backupDirectory);
            return new SonnetDbTelemetryBackupVerificationReport(result.IsValid, result.CheckedFiles, result.Errors);
        }

        /// <summary>
        /// 使用 SonnetDB 备份服务执行恢复预检，不写入目标目录。
        /// </summary>
        /// <param name="backupDirectory">备份目录。</param>
        /// <param name="targetDirectory">恢复目标目录。</param>
        /// <param name="overwrite">是否允许复用已存在的空目录。</param>
        /// <param name="verifyBeforeRestore">是否在预检时校验备份。</param>
        /// <returns>平台侧恢复预检结果。</returns>
        public SonnetDbTelemetryRestoreDryRunReport RestoreDryRun(string backupDirectory, string targetDirectory, bool overwrite = false, bool verifyBeforeRestore = true)
        {
            EnsureEmbeddedOperation(nameof(RestoreDryRun));
            var result = new BackupService().RestoreDryRun(new BackupRestoreOptions
            {
                BackupDirectory = backupDirectory,
                TargetDirectory = targetDirectory,
                Overwrite = overwrite,
                VerifyBeforeRestore = verifyBeforeRestore
            });

            return new SonnetDbTelemetryRestoreDryRunReport(
                result.IsValid,
                result.FileCount,
                result.TotalBytes,
                result.IndexCount,
                result.TargetDirectoryExists,
                result.TargetDirectoryEmpty,
                result.Errors);
        }

        /// <summary>
        /// 使用 SonnetDB 备份服务把备份离线恢复到新的嵌入式数据库目录。
        /// </summary>
        /// <param name="backupDirectory">备份目录。</param>
        /// <param name="targetDirectory">恢复目标目录。</param>
        /// <param name="overwrite">是否允许复用已存在的空目录。</param>
        /// <param name="verifyBeforeRestore">是否在恢复前校验备份。</param>
        /// <returns>平台侧备份结果摘要。</returns>
        public SonnetDbTelemetryBackupReport Restore(string backupDirectory, string targetDirectory, bool overwrite = false, bool verifyBeforeRestore = true)
        {
            EnsureEmbeddedOperation(nameof(Restore));
            var manifest = new BackupService().Restore(new BackupRestoreOptions
            {
                BackupDirectory = backupDirectory,
                TargetDirectory = targetDirectory,
                Overwrite = overwrite,
                VerifyBeforeRestore = verifyBeforeRestore
            });
            return ToBackupReport(manifest);
        }

        public Task<SonnetDbTelemetryReplayReport> ReplayFailureAsync(Guid deviceId, string keys, DateTime begin, DateTime end)
        {
            EnsureEmbeddedOperation(nameof(ReplayFailureAsync));
            using var connection = OpenConnection();
            var measurement = GetMeasurement(deviceId);
            var fields = ResolveFields(connection, measurement, SplitKeys(keys));
            var points = fields.Count == 0
                ? []
                : QueryTelemetry(connection, measurement, fields, begin, end);

            return Task.FromResult(new SonnetDbTelemetryReplayReport(
                _dataSource,
                measurement,
                points.Count,
                fields.Select(static x => x.Name).Order(StringComparer.Ordinal).ToArray()));
        }

        private List<TelemetryDataDto> GetTelemetryLatestCore(Guid deviceId, IReadOnlyList<string> keys)
        {
            using var connection = OpenConnection();
            var measurement = GetMeasurement(deviceId);
            var fields = ResolveFields(connection, measurement, keys);
            if (fields.Count == 0)
            {
                return [];
            }

            return fields
                .Select(field => QueryLatestTelemetry(connection, measurement, field))
                .Where(static x => x != null)
                .Select(static x => x!)
                .ToList();
        }

        private SndbConnection OpenConnection()
        {
            var connection = new SndbConnection(_connectionString);
            connection.Open();
            return connection;
        }

        internal string GetMeasurement(Guid deviceId)
        {
            return $"{_measurementPrefix}_{deviceId:N}";
        }

        /// <summary>解析回执适配器需要的远程目标。嵌入式数据库没有 HTTP 回执端点，因此不能启用该适配器。</summary>
        internal (Uri BaseAddress, string Database, string? Token) ReceiptTarget()
        {
            if (_providerMode != SndbProviderMode.Remote)
                throw new NotSupportedException("逐点回执适配器需要 SonnetDB 远程服务端。");
            var builder = new SndbConnectionStringBuilder(_connectionString);
            var database = builder.ResolveDatabase();
            if (string.IsNullOrWhiteSpace(database))
                throw new InvalidOperationException("逐点回执适配器需要明确的 SonnetDB Database。");
            if (!string.IsNullOrWhiteSpace(builder.Username))
                throw new NotSupportedException("逐点回执适配器当前使用 Bearer Token，暂不接受 Basic 账号。");
            if (string.IsNullOrWhiteSpace(builder.Token))
                throw new InvalidOperationException("逐点回执适配器需要 SonnetDB Token。");
            return (new Uri(builder.ResolveBaseUrl(), UriKind.Absolute), database, builder.Token);
        }

        private MeasurementSchemaInfo? EnsureMeasurement(SndbConnection connection, string measurement, IReadOnlyList<TelemetryData> telemetries)
        {
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.TelemetrySchema);
            var schemaLock = GetSchemaLock(measurement);
            lock (schemaLock)
            {
                if (TryGetCachedSchema(measurement, out var cached))
                {
                    return cached;
                }

                var existing = TryLoadSchema(connection, measurement);
                if (existing != null)
                {
                    return existing;
                }

                var fields = BuildFieldsFromTelemetry(measurement, telemetries);
                if (fields.Count == 0)
                {
                    _logger.LogWarning("SonnetDB measurement {Measurement} was not created because the payload has no writable telemetry fields.", measurement);
                    return null;
                }

                if (!_autoCreate)
                {
                    throw new InvalidOperationException($"SonnetDB measurement '{measurement}' does not exist. Create it before writing telemetry.");
                }

                using var command = connection.CreateCommand();
                command.CommandText = BuildCreateMeasurementSql(measurement, fields);
                command.ExecuteNonQuery();

                var schema = TryLoadSchema(connection, measurement) ?? new MeasurementSchemaInfo(fields);
                CacheSchema(measurement, schema);
                return schema;
            }
        }

        /// <summary>读取测量定义。复核队列字段冲突时绕过本地缓存，成功后更新缓存。</summary>
        private MeasurementSchemaInfo? TryLoadSchema(SndbConnection connection, string measurement, bool bypassCache = false)
        {
            if (!bypassCache && TryGetCachedSchema(measurement, out var cached))
            {
                return cached;
            }

            var columns = new List<ColumnInfo>();
            using var command = connection.CreateCommand();
            command.CommandText = $"DESCRIBE MEASUREMENT {QuoteIdentifier(measurement)}";
            DbDataReader reader;
            try
            {
                reader = command.ExecuteReader();
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("不存在", StringComparison.OrdinalIgnoreCase)
                                                       || ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            catch (SndbServerException ex) when (IsMissingMeasurement(ex))
            {
                return null;
            }

            using (reader)
            {
                while (reader.Read())
                {
                    var name = reader.GetString(reader.GetOrdinal("column_name"));
                    var columnType = reader.GetString(reader.GetOrdinal("column_type"));
                    var dataType = reader.GetString(reader.GetOrdinal("data_type"));
                    var role = string.Equals(columnType, "tag", StringComparison.OrdinalIgnoreCase)
                        ? ColumnRole.Tag
                        : ColumnRole.Field;

                    columns.Add(new ColumnInfo(name, role, role == ColumnRole.Tag ? DataType.String : ToIoTSharpDataType(dataType)));
                }
            }

            if (columns.Count == 0)
            {
                return null;
            }

            var schema = new MeasurementSchemaInfo(columns);
            if (!bypassCache)
            {
                CacheSchema(measurement, schema);
            }
            else if (_schemas.TryGetValue(measurement, out var previous))
            {
                // 反复复核同一冲突时复用原淘汰位点，避免队列因同一测量反复入队而膨胀。
                _schemas.TryUpdate(measurement, previous with { Schema = schema }, previous);
            }
            return schema;
        }

        private List<ColumnInfo> ResolveFields(SndbConnection connection, string measurement, IReadOnlyList<string> keys)
        {
            var schema = TryLoadSchema(connection, measurement);
            if (schema == null)
            {
                return [];
            }

            var names = keys.Count == 0
                ? schema.Fields.Keys.OrderBy(x => x, StringComparer.Ordinal)
                : keys.Where(schema.Fields.ContainsKey);

            return names
                .Where(static name => !string.Equals(name, IngestionKeyField, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .Select(name => schema.Fields[name])
                .ToList();
        }

        /// <summary>仅接受空对象或显式缺值的指标。非法字段名、保留名和无法转换的值不能当作空消息。</summary>
        internal static bool HasOnlyEmptyMetrics(PlayloadData message)
        {
            if (message.MsgBody == null)
                return false;
            foreach (var (name, value) in message.MsgBody)
            {
                if (value switch
                {
                    null or JsonElement { ValueKind: JsonValueKind.Null } => false,
                    string text => !string.IsNullOrWhiteSpace(text),
                    JsonElement { ValueKind: JsonValueKind.String } element => !string.IsNullOrWhiteSpace(element.GetString()),
                    _ => true
                })
                    return false;
                if (IsReservedColumnName(name) || string.Equals(name, IngestionKeyField, StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(name) || name.AsSpan().IndexOfAny(",=\n\r\t\"") >= 0)
                    return false;
            }
            return true;
        }

        /// <summary>仅带稳定身份的队列消息可以单独写入系统摄取键。</summary>
        private bool ShouldWriteMarkerOnly(PlayloadData message)
            => _autoCreate && !string.IsNullOrWhiteSpace(message.IngestionKey) && HasOnlyEmptyMetrics(message);

        private List<TelemetryData> AddIngestionMarker(PlayloadData message, List<TelemetryData> telemetries)
        {
            if (!_autoCreate || string.IsNullOrWhiteSpace(message.IngestionKey))
            {
                return telemetries;
            }

            var result = new List<TelemetryData>(telemetries.Count + 1);
            result.AddRange(telemetries);
            result.Add(new TelemetryData
            {
                DeviceId = message.DeviceId,
                DateTime = message.ts,
                DataSide = message.DataSide,
                KeyName = IngestionKeyField,
                Type = DataType.String,
                Value_String = message.IngestionKey,
                Value_DateTime = DateTime.UnixEpoch
            });
            return result;
        }

        /// <summary>只读核对已审核的未确认窗口。按设备、原始毫秒、摄取键和全部字段检查，不建表、不改写、不全表回查。</summary>
        internal async Task<bool> VerifyStoredBatchAsync(IReadOnlyList<PlayloadData> messages, CancellationToken cancellationToken)
        {
            if (!_autoCreate || messages.Count is 0 or > 1000)
                return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var token = deadline.Token;
            await using var connection = new SndbConnection(_connectionString);
            await connection.OpenAsync(token).ConfigureAwait(false);
            var projected = new PlayloadData[messages.Count];
            for (var i = 0; i < messages.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var schema = TryLoadSchema(connection, GetMeasurement(messages[i].DeviceId));
                if (schema == null)
                    return false;
                try
                {
                    projected[i] = ProjectForVerification(messages[i], schema);
                }
                catch (InvalidDataException)
                {
                    return false;
                }
            }
            var collisions = SameMillisecondGroups(projected);
            if (collisions.Count != 0 && !await VerifyPhysicalGroupsAsync(collisions.Values, token))
                return false;
            foreach (var message in projected)
            {
                token.ThrowIfCancellationRequested();
                if (collisions.ContainsKey((message.DeviceId, ToUnixMilliseconds(message.ts))))
                    continue;
                if (!TryGetVerificationFields(message, out var values))
                    return false;
                var timestamp = ToUnixMilliseconds(message.ts);
                using var command = connection.CreateCommand();
                var projection = string.Join(", ", values.Select(v => v.KeyName).Prepend(IngestionKeyField).Select(QuoteIdentifier));
                command.CommandText = $"SELECT time, {projection} FROM {QuoteIdentifier(GetMeasurement(message.DeviceId))} "
                    + $"WHERE time >= @begin AND time < @end AND {QuoteIdentifier(IngestionKeyField)} = @key LIMIT 2";
                command.Parameters.AddWithValue("@begin", timestamp);
                command.Parameters.AddWithValue("@end", timestamp + 1);
                command.Parameters.AddWithValue("@key", message.IngestionKey);
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.FieldCount != values.Count + 2
                    || reader.GetName(0) != "time" || reader.GetName(1) != IngestionKeyField
                    || ToUnixMilliseconds(ReadTime(reader.GetValue(0))) != timestamp
                    || !string.Equals(reader.GetString(1), message.IngestionKey, StringComparison.Ordinal))
                    return false;
                for (int i = 0; i < values.Count; i++)
                {
                    var field = values[i];
                    if (reader.GetName(i + 2) != field.KeyName || reader.IsDBNull(i + 2)
                        || !MatchesStoredField(field, message.MsgBody[field.KeyName], reader.GetValue(i + 2)))
                        return false;
                }
                if (await reader.ReadAsync(token).ConfigureAwait(false))
                    return false;
            }
            return true;
        }

        /// <summary>按实际非空指标对账。全空消息也必须核实原时间和摄取键，不能放过非法字段或转换失败。</summary>
        internal static bool TryGetVerificationFields(PlayloadData message, out List<TelemetryData> values)
        {
            values = [];
            if (message.DeviceId == Guid.Empty || message.ts == default || string.IsNullOrEmpty(message.IngestionKey)
                || message.MsgBody is null or { Count: > 512 } || message.MsgBody.ContainsKey(IngestionKeyField))
                return false;
            values = ToTelemetryData(message, out var supplied);
            return values.Count == supplied && (supplied > 0 || HasOnlyEmptyMetrics(message))
                && !message.MsgBody.Keys.Any(name => IsReservedColumnName(name)
                    || string.Equals(name, IngestionKeyField, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>按写入时的字段类型精确对账。整数写入浮点列须能无损往返，避免用已经舍入的值确认原消息。</summary>
        internal static bool MatchesStoredField(TelemetryData field, object raw, object stored)
        {
            // 队列 JSON 数字在 FillKVToMe 中统一转为 Double，须先复核原始整数的精度。
            if (raw is JsonElement { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var integer)
                && (Int128)(double)integer != integer)
                return false;

            if (stored is double actual && field.Type == DataType.Long && field.Value_Long is long value)
                return (Int128)(double)value == value && actual == (double)value;

            return TryGetFieldValue(field, ToFieldDataType(field.Type), out var expected) && Equals(stored, expected);
        }

        /// <summary>优先在写入毫秒内核对摄取键。旧消息重放可能重新生成时间戳，未命中时仍按原键核验。</summary>
        private static bool HasPersistedIngestionKey(
            SndbConnection connection,
            string measurement,
            MeasurementSchemaInfo schema,
            PlayloadData message)
        {
            if (string.IsNullOrWhiteSpace(message.IngestionKey)
                || !schema.Fields.ContainsKey(IngestionKeyField))
            {
                return false;
            }

            var timestamp = ToUnixMilliseconds(message.ts);
            return ContainsKey(atTimestamp: true) || ContainsKey(atTimestamp: false);

            bool ContainsKey(bool atTimestamp)
            {
                using var command = connection.CreateCommand();
                var range = atTimestamp ? "time >= @begin AND time < @end AND " : string.Empty;
                command.CommandText = $"SELECT time FROM {QuoteIdentifier(measurement)} WHERE {range}{QuoteIdentifier(IngestionKeyField)} = @ingestionKey LIMIT 1";
                if (atTimestamp)
                {
                    command.Parameters.AddWithValue("@begin", timestamp);
                    command.Parameters.AddWithValue("@end", timestamp + 1);
                }
                command.Parameters.AddWithValue("@ingestionKey", message.IngestionKey);
                using var reader = command.ExecuteReader();
                return reader.Read();
            }
        }

        /// <summary>按列类型解析写入值，并区分可定位到输入字段的冲突和存储配置问题。</summary>
        private List<FieldWrite> ResolveWritableFields(
            string measurement,
            MeasurementSchemaInfo schema,
            IReadOnlyList<TelemetryData> telemetries,
            out int skipped,
            out bool schemaChanged,
            out FieldConflict? conflict,
            bool verifyNewAlias = false)
        {
            var writable = new List<FieldWrite>(telemetries.Count);
            var seen = new HashSet<string>(telemetries.Count, StringComparer.Ordinal);
            skipped = 0;
            schemaChanged = false;
            conflict = null;

            foreach (var telemetry in telemetries)
            {
                var reserved = IsReservedColumnName(telemetry.KeyName);
                if (reserved || !seen.Add(telemetry.KeyName))
                {
                    skipped++;
                    conflict ??= new FieldConflict(telemetry.KeyName, reserved ? "reserved_field" : "duplicate_field");
                    continue;
                }

                var incoming = ToFieldDataType(telemetry.Type);
                var name = telemetry.KeyName == IngestionKeyField
                    ? telemetry.KeyName : ResolveFieldName(telemetry.KeyName, incoming, schema);
                if (name == null || (name != telemetry.KeyName &&
                    ((verifyNewAlias && !schema.Fields.ContainsKey(name)) || HasExplicitField(telemetries, name))))
                {
                    skipped++;
                    var original = schema.Columns[telemetry.KeyName];
                    conflict ??= new FieldConflict(telemetry.KeyName, $"type_mismatch:{telemetry.Type}->{original.DataType}", VerifySchema: true);
                    continue;
                }

                if (!schema.Fields.TryGetValue(name, out var field))
                {
                    if (!_autoCreate)
                    {
                        skipped++;
                        continue;
                    }

                    field = new ColumnInfo(name, ColumnRole.Field, incoming);
                    schemaChanged = true;
                }
                else if (CanPromoteLongFieldToDouble(field, telemetry))
                {
                    field = field with { DataType = DataType.Double };
                    schemaChanged = true;
                }

                if (!TryGetFieldValue(telemetry, field.DataType, out var value))
                {
                    skipped++;
                    if (telemetry.KeyName != IngestionKeyField)
                    {
                        conflict ??= new FieldConflict(telemetry.KeyName, $"type_mismatch:{telemetry.Type}->{field.DataType}", VerifySchema: true);
                    }
                    _logger.LogWarning("SonnetDB measurement {Measurement} skipped telemetry key {KeyName} because the payload type {PayloadType} does not match FIELD type {FieldType}.", measurement, telemetry.KeyName, telemetry.Type, field.DataType);
                    continue;
                }

                writable.Add(new FieldWrite(field, value));
            }

            if (skipped > 0)
            {
                _logger.LogWarning("SonnetDB measurement {Measurement} skipped {Count} telemetry fields because they are missing from schema or type-incompatible.", measurement, skipped);
            }

            return writable;
        }

        private static bool CanPromoteLongFieldToDouble(ColumnInfo field, TelemetryData telemetry)
        {
            return field.DataType == DataType.Long
                && telemetry.Type == DataType.Double
                && telemetry.Value_Double.HasValue;
        }

        private void RefreshSchema(SndbConnection connection, string measurement)
        {
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.TelemetrySchema);
            _schemas.TryRemove(measurement, out _);
            _ = TryLoadSchema(connection, measurement);
        }

        private bool TryGetCachedSchema(string measurement, out MeasurementSchemaInfo schema)
        {
            if (_schemas.TryGetValue(measurement, out var cached))
            {
                schema = cached.Schema;
                return true;
            }

            schema = null!;
            return false;
        }

        private void CacheSchema(string measurement, MeasurementSchemaInfo schema)
        {
            if (_schemaCacheLimit <= 0)
            {
                return;
            }

            var version = Interlocked.Increment(ref _schemaCacheVersion);
            var cached = new CachedMeasurementSchema(schema, version);
            _schemas[measurement] = cached;
            _schemaCacheEntries.Enqueue(new CachedSchemaEntry(measurement, version));
            TrimSchemaCache();
        }

        private void TrimSchemaCache()
        {
            while (_schemas.Count > _schemaCacheLimit && _schemaCacheEntries.TryDequeue(out var entry))
            {
                if (_schemas.TryGetValue(entry.Measurement, out var cached)
                    && cached.Version == entry.Version)
                {
                    _schemas.TryRemove(new KeyValuePair<string, CachedMeasurementSchema>(entry.Measurement, cached));
                }
            }
        }

        private static object[] CreateSchemaLocks()
        {
            var locks = new object[SchemaLockStripeCount];
            for (var i = 0; i < locks.Length; i++)
            {
                locks[i] = new object();
            }

            return locks;
        }

        private object GetSchemaLock(string measurement)
        {
            var hash = (uint)StringComparer.Ordinal.GetHashCode(measurement);
            return _schemaLocks[hash % (uint)_schemaLocks.Length];
        }

        private List<TelemetryDataDto> QueryTelemetry(SndbConnection connection, string measurement, IReadOnlyList<ColumnInfo> fields, DateTime? begin, DateTime? end)
        {
            var data = new List<TelemetryDataDto>();
            using var command = connection.CreateCommand();

            var projection = string.Join(", ", fields.Select(x => QuoteIdentifier(x.Name)));
            var sql = new StringBuilder();
            sql.Append($"SELECT time, {projection} FROM {QuoteIdentifier(measurement)}");

            if (begin.HasValue)
            {
                AppendWhereOrAnd(sql);
                sql.Append("time >= @begin");
                command.Parameters.AddWithValue("@begin", ToUnixMilliseconds(begin.Value));
            }

            if (end.HasValue)
            {
                AppendWhereOrAnd(sql);
                sql.Append("time < @end");
                command.Parameters.AddWithValue("@end", ToUnixMilliseconds(end.Value));
            }

            command.CommandText = sql.ToString();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var time = ReadTime(reader.GetValue(reader.GetOrdinal("time")));
                foreach (var field in fields)
                {
                    var ordinal = reader.GetOrdinal(field.Name);
                    if (reader.IsDBNull(ordinal))
                    {
                        continue;
                    }

                    var value = ReadValue(reader.GetValue(ordinal), field.DataType);
                    if (value != null)
                    {
                        data.Add(new TelemetryDataDto
                        {
                            DateTime = time,
                            KeyName = field.Name,
                            DataType = field.DataType,
                            Value = value
                        });
                    }
                }
            }

            return data;
        }

        private TelemetryDataDto? QueryLatestTelemetry(SndbConnection connection, string measurement, ColumnInfo field)
        {
            using var command = connection.CreateCommand();
            // 让引擎处理乱序、稀疏字段和最新值选择，远程只传回一个候选点。
            command.CommandText = $"SELECT time, {QuoteIdentifier(field.Name)} FROM {QuoteIdentifier(measurement)} WHERE {QuoteIdentifier(field.Name)} IS NOT NULL ORDER BY time DESC LIMIT 1";
            using var reader = command.ExecuteReader();
            TelemetryDataDto? latest = null;
            while (reader.Read())
            {
                var ordinal = reader.GetOrdinal(field.Name);
                if (reader.IsDBNull(ordinal))
                {
                    continue;
                }

                var value = ReadValue(reader.GetValue(ordinal), field.DataType);
                if (value == null)
                {
                    continue;
                }

                var time = ReadTime(reader.GetValue(reader.GetOrdinal("time")));
                if (latest != null && latest.DateTime > time)
                {
                    continue;
                }

                latest = new TelemetryDataDto
                {
                    DateTime = time,
                    KeyName = field.Name,
                    DataType = field.DataType,
                    Value = value
                };
            }

            return latest;
        }

        private bool TryQueryAggregateTelemetry(
            SndbConnection connection,
            string measurement,
            IReadOnlyList<ColumnInfo> fields,
            DateTime begin,
            DateTime end,
            TimeSpan every,
            Aggregate aggregate,
            out List<TelemetryDataDto> data)
        {
            data = [];
            var aggregateFunction = ToSonnetAggregateFunction(aggregate);
            if (aggregateFunction == null)
            {
                return false;
            }

            if (every == TimeSpan.Zero)
            {
                every = TimeSpan.FromMinutes(1);
            }

            var numericFields = fields
                .Where(static x => x.DataType is DataType.Double or DataType.Long)
                .ToArray();
            if (numericFields.Length == 0 || every <= TimeSpan.Zero || end <= begin)
            {
                return true;
            }

            var bucketCount = (int)((end - begin).Ticks / every.Ticks);
            var bucketMilliseconds = (long)every.TotalMilliseconds;
            // 引擎的 time 桶按 Unix epoch 对齐；非对齐范围保留既有 begin 起点语义。
            if (bucketMilliseconds > 0 && every.Ticks % TimeSpan.TicksPerMillisecond == 0
                && ToUnixMilliseconds(begin) % bucketMilliseconds == 0 && bucketCount > 0)
            {
                using var command = connection.CreateCommand();
                var projections = numericFields.Select((field, index) => $"{aggregateFunction}({QuoteIdentifier(field.Name)}) AS {QuoteIdentifier("value" + index)}");
                command.CommandText = $"SELECT time, {string.Join(", ", projections)} FROM {QuoteIdentifier(measurement)} WHERE time >= @begin AND time < @end GROUP BY time({bucketMilliseconds}ms) ORDER BY time";
                command.Parameters.AddWithValue("@begin", ToUnixMilliseconds(begin));
                command.Parameters.AddWithValue("@end", ToUnixMilliseconds(begin + bucketCount * every));
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var bucketEnd = ReadTime(reader.GetValue(0)) + every;
                    for (var index = 0; index < numericFields.Length; index++)
                    {
                        if (reader.IsDBNull(index + 1)) continue;
                        var field = numericFields[index];
                        data.Add(new TelemetryDataDto
                        {
                            DateTime = bucketEnd,
                            KeyName = field.Name,
                            DataType = field.DataType,
                            Value = ConvertAggregateValue(reader.GetValue(index + 1), field, aggregate)
                        });
                    }
                }
                return true;
            }
            for (var i = 0; i < bucketCount; i++)
            {
                var bucketBegin = begin + (i * every);
                var bucketEnd = begin + ((i + 1) * every);
                foreach (var field in numericFields)
                {
                    var value = QueryAggregateValue(connection, measurement, field, bucketBegin, bucketEnd, aggregateFunction, aggregate);
                    if (value == null)
                    {
                        continue;
                    }

                    data.Add(new TelemetryDataDto
                    {
                        DateTime = bucketEnd,
                        KeyName = field.Name,
                        DataType = field.DataType,
                        Value = value
                    });
                }
            }

            return true;
        }

        private static object? QueryAggregateValue(
            SndbConnection connection,
            string measurement,
            ColumnInfo field,
            DateTime begin,
            DateTime end,
            string aggregateFunction,
            Aggregate aggregate)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {aggregateFunction}({QuoteIdentifier(field.Name)}) FROM {QuoteIdentifier(measurement)} WHERE time >= @begin AND time < @end";
            command.Parameters.AddWithValue("@begin", ToUnixMilliseconds(begin));
            command.Parameters.AddWithValue("@end", ToUnixMilliseconds(end));
            var raw = command.ExecuteScalar();
            if (raw == null || raw == DBNull.Value)
            {
                return null;
            }

            return ConvertAggregateValue(raw, field, aggregate);
        }

        /// <summary>保留平台既有整数聚合返回合同，统一单桶与引擎分组查询的映射。</summary>
        private static object ConvertAggregateValue(object raw, ColumnInfo field, Aggregate aggregate)
        {
            if (field.DataType == DataType.Long && aggregate != Aggregate.Mean)
            {
                return Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            }

            if (field.DataType == DataType.Long && aggregate == Aggregate.Mean)
            {
                return (long)Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            }

            return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
        }

        private static string? ToSonnetAggregateFunction(Aggregate aggregate)
        {
            return aggregate switch
            {
                Aggregate.Mean => "avg",
                Aggregate.Median => "median",
                Aggregate.Last => "last",
                Aggregate.First => "first",
                Aggregate.Max => "max",
                Aggregate.Min => "min",
                Aggregate.Sum => "sum",
                _ => null
            };
        }

        private static void AppendWhereOrAnd(StringBuilder sql)
        {
            sql.Append(sql.ToString().Contains(" WHERE ", StringComparison.Ordinal) ? " AND " : " WHERE ");
        }

        private int InsertTelemetry(SndbConnection connection, string measurement, DateTime timestamp, IReadOnlyList<FieldWrite> writes)
        {
            using var command = connection.CreateCommand();
            var columns = new List<string> { "time" };
            var values = new List<string> { "@time" };

            command.Parameters.AddWithValue("@time", ToUnixMilliseconds(timestamp));

            for (var i = 0; i < writes.Count; i++)
            {
                var parameterName = $"@value{i}";
                columns.Add(QuoteIdentifier(writes[i].Field.Name));
                values.Add(parameterName);
                command.Parameters.AddWithValue(parameterName, writes[i].Value);
            }

            command.CommandText = $"INSERT INTO {QuoteIdentifier(measurement)} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)})";
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.TelemetrySql);
            try
            {
                return CheckWrittenRows(command.ExecuteNonQuery(), 1);
            }
            catch (Exception ex) when (IsUnknownQueueWrite(ex))
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
        }

        /// <summary>
        /// 发送有界 SQL 批次。完整读取每条语句的结束记录后，结果才能用于事件总线确认。
        /// </summary>
        private static async ValueTask InsertTelemetryGroupsAsync(SndbConnection connection,
            IReadOnlyList<BatchWriteGroup> groups, BatchWriteProgress progress)
        {
            using var command = connection.CreateCommand();
            var statements = new string[groups.Count];
            for (var index = 0; index < groups.Count; index++)
            {
                statements[index] = BuildTelemetryInsert(command, groups[index], index);
            }
            command.CommandText = string.Join(";\n", statements);
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.TelemetrySql);
            if (progress.Diagnostics is { } diagnostics) diagnostics.Requests++;
            try
            {
                if (groups.Count == 1)
                {
                    var affected = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                    progress.WrittenRows += CheckWrittenRows(affected, groups[0].Rows.Count);
                    return;
                }

                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(
                    connection.ConnectionTimeout > 0 ? connection.ConnectionTimeout : 30));
                await using var reader = await command.ExecuteReaderAsync(deadline.Token).ConfigureAwait(false);
                for (var index = 0; index < groups.Count; index++)
                {
                    if (index > 0 && !await reader.NextResultAsync(deadline.Token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("SonnetDB did not return every telemetry INSERT result.");
                    }
                    if (await reader.ReadAsync(deadline.Token).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("SonnetDB returned rows for a telemetry INSERT.");
                    }
                    progress.WrittenRows += CheckWrittenRows(reader.RecordsAffected, groups[index].Rows.Count);
                }
                if (await reader.NextResultAsync(deadline.Token).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("SonnetDB returned an extra telemetry INSERT result.");
                }
            }
            catch (Exception ex) when (IsUnknownQueueWrite(ex))
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
        }

        private static bool IsUnknownQueueWrite(Exception exception)
            => SonnetDbWriteRecovery.IsEnabled && SonnetDbWriteRecovery.Classify(exception) == SonnetDbWriteRecovery.Outcome.None;

        private static int CheckWrittenRows(int actual, int expected)
        {
            if (actual != expected)
            {
                throw new InvalidOperationException($"SonnetDB reported {actual} telemetry rows for an INSERT of {expected} rows.");
            }
            return actual;
        }

        private static void RejectSkippedQueueValues(int skipped)
        {
            if (skipped > 0 && SonnetDbWriteRecovery.IsEnabled)
            {
                throw new InvalidOperationException($"SonnetDB cannot write {skipped} values from the queued telemetry message.");
            }
        }

        /// <summary>每个 INSERT 只计一次测量和列名。每行仍预留时间、数值、分隔符和字符串转义空间。</summary>
        private static long EstimateStatementBytes(string measurement, List<FieldWrite> fields, bool append)
        {
            long bytes = append ? 48L : 96L + 6L * measurement.Length;
            foreach (var field in fields)
            {
                bytes += append ? 64L : 64L + 6L * field.Field.Name.Length;
                if (field.Value is string text)
                    bytes += 6L * text.Length;
            }
            return bytes;
        }

        /// <summary>在同一个缓冲区内生成参数化 INSERT，参数仍由驱动按原类型绑定。</summary>
        private static string BuildTelemetryInsert(SndbCommand command, BatchWriteGroup group, int statementIndex)
        {
            var sql = new StringBuilder("INSERT INTO ").Append(QuoteIdentifier(group.Measurement)).Append(" (time");
            foreach (var field in group.Fields)
                sql.Append(", ").Append(QuoteIdentifier(field.Name));
            sql.Append(") VALUES ");
            for (var rowIndex = 0; rowIndex < group.Rows.Count; rowIndex++)
            {
                var row = group.Rows[rowIndex];
                var timeParameter = $"@time{statementIndex}_{rowIndex}";
                if (rowIndex > 0)
                    sql.Append(", ");
                sql.Append('(').Append(timeParameter);
                command.Parameters.AddWithValue(timeParameter, ToUnixMilliseconds(row.Timestamp));

                for (var fieldIndex = 0; fieldIndex < group.Fields.Count; fieldIndex++)
                {
                    var parameterName = $"@value{statementIndex}_{rowIndex}_{fieldIndex}";
                    sql.Append(", ").Append(parameterName);
                    command.Parameters.AddWithValue(parameterName, row.Values[fieldIndex]);
                }

                sql.Append(')');
            }

            return sql.ToString();
        }

        private List<ColumnInfo> BuildFieldsFromTelemetry(string measurement, IReadOnlyList<TelemetryData> telemetries)
        {
            var fields = new List<ColumnInfo>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var telemetry in telemetries)
            {
                if (string.IsNullOrWhiteSpace(telemetry.KeyName))
                {
                    continue;
                }

                if (IsReservedColumnName(telemetry.KeyName))
                {
                    _logger.LogWarning("SonnetDB measurement {Measurement} skipped telemetry key {KeyName} because it conflicts with a reserved column.", measurement, telemetry.KeyName);
                    continue;
                }

                if (!seen.Add(telemetry.KeyName))
                {
                    continue;
                }

                fields.Add(new ColumnInfo(telemetry.KeyName, ColumnRole.Field, ToFieldDataType(telemetry.Type)));
            }

            return fields;
        }

        private static string BuildCreateMeasurementSql(string measurement, IReadOnlyList<ColumnInfo> fields)
        {
            var sql = new StringBuilder();
            sql.Append($"CREATE MEASUREMENT IF NOT EXISTS {QuoteIdentifier(measurement)} (");
            for (var i = 0; i < fields.Count; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                var field = fields[i];
                sql.Append(QuoteIdentifier(field.Name));
                sql.Append(" FIELD ");
                sql.Append(GetSonnetFieldType(field.DataType));
            }

            sql.Append(')');
            return sql.ToString();
        }

        /// <summary>转换单条或批量写入的有效测点，保留队列中 JSON 对象和数组的原文。</summary>
        internal static List<TelemetryData> ToTelemetryData(PlayloadData msg)
            => ToTelemetryData(msg, out _);

        /// <summary>只省略顶层空指标。独立统计非空输入数量，让回执及对账仍能发现转换失败的字段。</summary>
        internal static List<TelemetryData> ToTelemetryData(PlayloadData msg, out int supplied)
        {
            supplied = msg.MsgBody.Count;
            var telemetries = new List<TelemetryData>(msg.MsgBody.Count);
            foreach (var item in msg.MsgBody)
            {
                if (item.Value is null or JsonElement { ValueKind: JsonValueKind.Null })
                {
                    supplied--;
                    continue;
                }

                var telemetry = new TelemetryData
                {
                    DateTime = msg.ts,
                    DeviceId = msg.DeviceId,
                    KeyName = item.Key,
                    DataSide = msg.DataSide,
                    Value_DateTime = DateTime.UnixEpoch
                };
                // 与规则侧 PlayloadData.ToDictionary 一致，直接取原文，避免重复序列化或丢失嵌套字段。
                if (item.Value is JsonElement { ValueKind: JsonValueKind.Object or JsonValueKind.Array } element)
                {
                    telemetry.Type = DataType.String;
                    telemetry.Value_String = element.GetRawText();
                }
                else
                {
                    telemetry.FillKVToMe(item);
                }

                if (telemetry.Type == DataType.String && telemetry.Value_String is { } text && string.IsNullOrWhiteSpace(text))
                {
                    supplied--;
                    continue;
                }
                if (HasValue(telemetry))
                {
                    telemetries.Add(telemetry);
                }
            }

            return telemetries;
        }

        private static bool HasValue(TelemetryData telemetry)
        {
            return telemetry.Type switch
            {
                DataType.Boolean => telemetry.Value_Boolean.HasValue,
                DataType.String => telemetry.Value_String != null,
                DataType.Long => telemetry.Value_Long.HasValue,
                DataType.Double => telemetry.Value_Double.HasValue,
                DataType.Json => telemetry.Value_Json != null,
                DataType.XML => telemetry.Value_XML != null,
                DataType.Binary => telemetry.Value_Binary != null,
                DataType.DateTime => telemetry.Value_DateTime.HasValue,
                _ => false
            };
        }

        internal static bool TryGetFieldValue(TelemetryData telemetry, DataType dataType, out object value)
        {
            value = DBNull.Value;
            switch (dataType)
            {
                case DataType.Boolean when telemetry.Type == DataType.Boolean && telemetry.Value_Boolean.HasValue:
                    value = telemetry.Value_Boolean.Value;
                    return true;
                case DataType.String:
                    var text = ToFieldString(telemetry);
                    if (text == null)
                    {
                        return false;
                    }

                    value = text;
                    return true;
                case DataType.Long when telemetry.Type == DataType.Long && telemetry.Value_Long.HasValue:
                    value = telemetry.Value_Long.Value;
                    return true;
                case DataType.Long when telemetry.Type == DataType.DateTime && telemetry.Value_DateTime.HasValue:
                    value = ToUnixMilliseconds(telemetry.Value_DateTime.Value);
                    return true;
                case DataType.Double when telemetry.Type == DataType.Double && telemetry.Value_Double.HasValue:
                    value = telemetry.Value_Double.Value;
                    return true;
                case DataType.Double when telemetry.Type == DataType.Long && telemetry.Value_Long.HasValue:
                    value = Convert.ToDouble(telemetry.Value_Long.Value, CultureInfo.InvariantCulture);
                    return true;
                default:
                    return false;
            }
        }

        private static string? ToFieldString(TelemetryData telemetry)
        {
            return telemetry.Type switch
            {
                DataType.String => telemetry.Value_String,
                DataType.Json => telemetry.Value_Json,
                DataType.XML => telemetry.Value_XML,
                DataType.Binary when telemetry.Value_Binary != null => Convert.ToBase64String(telemetry.Value_Binary),
                _ => null
            };
        }

        private static object? ReadValue(object value, DataType dataType)
        {
            if (value == DBNull.Value)
            {
                return null;
            }

            return dataType switch
            {
                DataType.Boolean => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
                DataType.String => Convert.ToString(value, CultureInfo.InvariantCulture),
                DataType.Long => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                DataType.Double => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            };
        }

        private static DateTime ReadTime(object value)
        {
            return value switch
            {
                DateTime dateTime => dateTime,
                DateTimeOffset dateTimeOffset => dateTimeOffset.UtcDateTime,
                long milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime,
                int milliseconds => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime,
                _ => Convert.ToDateTime(value, CultureInfo.InvariantCulture)
            };
        }

        internal static long ToUnixMilliseconds(DateTime dateTime)
        {
            var utc = dateTime.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)
                : dateTime.ToUniversalTime();
            return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        }

        internal static bool IsReservedColumnName(string columnName)
        {
            return string.Equals(columnName, "time", StringComparison.OrdinalIgnoreCase);
        }

        internal static DataType ToFieldDataType(DataType dataType)
        {
            return dataType switch
            {
                DataType.Boolean => DataType.Boolean,
                DataType.Long or DataType.DateTime => DataType.Long,
                DataType.Double => DataType.Double,
                DataType.String or DataType.Json or DataType.XML or DataType.Binary => DataType.String,
                _ => DataType.String
            };
        }

        private static string GetSonnetFieldType(DataType dataType)
        {
            return dataType switch
            {
                DataType.Boolean => "BOOL",
                DataType.Long => "INT",
                DataType.Double => "FLOAT",
                DataType.String => "STRING",
                _ => "STRING"
            };
        }

        private static DataType ToIoTSharpDataType(string sonnetDataType)
        {
            return sonnetDataType.ToLowerInvariant() switch
            {
                "boolean" or "bool" => DataType.Boolean,
                "int64" or "int" => DataType.Long,
                "float64" or "float" or "double" => DataType.Double,
                "string" => DataType.String,
                _ => DataType.String
            };
        }

        private static string[] SplitKeys(string keys)
        {
            if (string.IsNullOrWhiteSpace(keys))
            {
                return [];
            }

            return keys
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        private static SonnetDBStorageOptions ParseStorageOptions(string connectionString)
        {
            var raw = new DbConnectionStringBuilder
            {
                ConnectionString = connectionString
            };
            var sonnetConnection = new SndbConnectionStringBuilder();

            foreach (string key in raw.Keys)
            {
                if (!StorageOptionNames.Contains(key))
                {
                    sonnetConnection[key] = raw[key];
                }
            }

            var measurementPrefix = GetOption(raw, "MeasurementPrefix")
                                    ?? GetOption(raw, "Measurement")
                                    ?? GetOption(raw, "MeasurementName")
                                    ?? DefaultMeasurement;

            if (string.IsNullOrWhiteSpace(measurementPrefix))
            {
                measurementPrefix = DefaultMeasurement;
            }

            return new SonnetDBStorageOptions(
                sonnetConnection.ConnectionString,
                sonnetConnection.DataSource,
                sonnetConnection.ResolveMode(),
                measurementPrefix.Trim(),
                GetBoolOption(raw, "AutoCreate", true),
                GetIntOption(raw, "SchemaCacheLimit")
                ?? GetIntOption(raw, "SchemaCacheSize")
                ?? GetIntOption(raw, "MaxSchemaCacheSize")
                ?? DefaultSchemaCacheLimit,
                Math.Clamp(GetIntOption(raw, "RemoteWriteBatchSize") ?? 1, 1, MaxRemoteWriteBatchSize),
                GetBoolOption(raw, "RemoteGroupByDevice", false));
        }

        private void EnsureEmbeddedOperation(string operation)
        {
            if (_providerMode != SndbProviderMode.Embedded)
            {
                throw new NotSupportedException($"SonnetDB telemetry {operation} is only available for embedded Data Source paths. Use the SonnetDB server maintenance API for remote deployments.");
            }
        }

        private static SonnetDbTelemetryBackupReport ToBackupReport(BackupManifest manifest)
        {
            return new SonnetDbTelemetryBackupReport(
                manifest.SourceRoot,
                manifest.CreatedUtc,
                manifest.Files.Count,
                manifest.Consistency.TotalBytes,
                manifest.Models.Measurements.Count,
                manifest.Consistency.CheckpointLsn,
                manifest.Consistency.SegmentCount);
        }

        private static string? GetOption(DbConnectionStringBuilder builder, string key)
        {
            return builder.TryGetValue(key, out var value) ? value?.ToString() : null;
        }

        private static bool GetBoolOption(DbConnectionStringBuilder builder, string key, bool defaultValue)
        {
            var value = GetOption(builder, key);
            return bool.TryParse(value, out var result) ? result : defaultValue;
        }

        /// <summary>
        /// 判断服务端异常是否表示目标测量不存在，兼容 REST 状态码和帧协议的带内错误。
        /// </summary>
        /// <param name="ex">SonnetDB 服务端异常。</param>
        /// <returns>仅当异常明确表示测量不存在时返回 <see langword="true"/>。</returns>
        internal static bool IsMissingMeasurement(SndbServerException ex)
        {
            var supportedTransportStatus = ex.StatusCode == HttpStatusCode.BadRequest
                || ex.StatusCode == HttpStatusCode.OK;
            var message = ex.ServerMessage;

            return supportedTransportStatus
                && string.Equals(ex.Error, "sql_error", StringComparison.Ordinal)
                && (message.Contains("measurement", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("测量", StringComparison.Ordinal))
                && (message.Contains("不存在", StringComparison.Ordinal)
                    || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("not found", StringComparison.OrdinalIgnoreCase));
        }

        private static int? GetIntOption(DbConnectionStringBuilder builder, string key)
        {
            var value = GetOption(builder, key);
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
                ? Math.Max(0, result)
                : null;
        }

        private static string QuoteIdentifier(string identifier)
        {
            return "\"" + identifier.Replace("\"", "\"\"") + "\"";
        }

        private enum ColumnRole
        {
            Tag,
            Field
        }

        private sealed record ColumnInfo(string Name, ColumnRole Role, DataType DataType);

        /// <summary>每批独立记录已确认行数，后续异步读取失败时仍保留已写入的前缀。</summary>
        private sealed class BatchWriteProgress
        {
            public int WrittenRows { get; set; }
            public SonnetDbWriteWindow.Batch? Diagnostics { get; set; }
        }

        private sealed record FieldWrite(ColumnInfo Field, object Value);

        private readonly record struct FieldConflict(string Name, string Reason, bool VerifySchema = false);

        private sealed record CachedMeasurementSchema(MeasurementSchemaInfo Schema, long Version);

        private readonly record struct CachedSchemaEntry(string Measurement, long Version);

        private sealed class MeasurementSchemaInfo
        {
            public MeasurementSchemaInfo(IEnumerable<ColumnInfo> columns)
            {
                Columns = columns.ToDictionary(x => x.Name, StringComparer.Ordinal);
                Fields = Columns
                    .Where(x => x.Value.Role == ColumnRole.Field)
                    .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            }

            public IReadOnlyDictionary<string, ColumnInfo> Columns { get; }

            public IReadOnlyDictionary<string, ColumnInfo> Fields { get; }
        }

        private sealed record SonnetDBStorageOptions(
            string ConnectionString,
            string DataSource,
            SndbProviderMode ProviderMode,
            string MeasurementPrefix,
            bool AutoCreate,
            int SchemaCacheLimit,
            int RemoteWriteBatchSize,
            bool RemoteGroupByDevice);

        private sealed class BatchWriteGroup
        {
            public BatchWriteGroup(string measurement, IReadOnlyList<FieldWrite> writes)
            {
                Measurement = measurement;
                Fields = writes.Select(static write => write.Field).ToArray();
            }

            public string Measurement { get; }

            public IReadOnlyList<ColumnInfo> Fields { get; }

            public List<BatchWriteRow> Rows { get; } = [];

            public bool CanAppend(string measurement, IReadOnlyList<FieldWrite> writes)
            {
                if (Rows.Count >= MaxRowsPerInsert || Measurement != measurement || Fields.Count != writes.Count)
                {
                    return false;
                }
                for (var index = 0; index < Fields.Count; index++)
                {
                    if (Fields[index] != writes[index].Field)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        private sealed record BatchWriteRow(DateTime Timestamp, IReadOnlyList<object> Values);
    }

    public sealed record SonnetDbTelemetryBackupReport(
        string SourceRoot,
        DateTimeOffset CreatedUtc,
        int FileCount,
        long TotalBytes,
        int MeasurementCount,
        long CheckpointLsn,
        int SegmentCount);

    public sealed record SonnetDbTelemetryBackupVerificationReport(
        bool IsValid,
        int CheckedFiles,
        IReadOnlyList<string> Errors);

    public sealed record SonnetDbTelemetryRestoreDryRunReport(
        bool IsValid,
        int FileCount,
        long TotalBytes,
        int IndexCount,
        bool TargetDirectoryExists,
        bool TargetDirectoryEmpty,
        IReadOnlyList<string> Errors);

    public sealed record SonnetDbTelemetryReplayReport(
        string DataSource,
        string Measurement,
        int PointCount,
        IReadOnlyList<string> Fields);

    public sealed record SonnetDbTelemetryBatchWriteReport(
        int MessageCount,
        int BatchCount,
        int WrittenRows,
        int TelemetryValueCount,
        int SkippedTelemetryValueCount,
        bool IsComplete);

}
