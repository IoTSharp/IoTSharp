using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Extensions;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace IoTSharp.EventBus
{

    public class EventBusSubscriber
    {

        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly IStorage _storage;
        private readonly IEasyCachingProvider _caching;
        private readonly EventBusOption _eventBusOption;
        private readonly SonnetDbReceiptWriter? _receiptWriter;

        public EventBusSubscriber(ILogger logger, IServiceScopeFactory scopeFactor
           , IStorage storage, IEasyCachingProviderFactory factory, EventBusOption eventBusOption
           , SonnetDbReceiptWriter? receiptWriter = null
            )
        {
            string _hc_Caching = $"{nameof(CachingUseIn)}-{Enum.GetName(eventBusOption.AppSettings.CachingUseIn)}";
            _logger = logger;
            _scopeFactor = scopeFactor;
            _storage = storage;
            _caching = factory.GetCachingProvider(_hc_Caching);
            _eventBusOption = eventBusOption;
            _receiptWriter = receiptWriter;
        }
        public async Task StoreAttributeData(PlayloadData msg)
        {
            await StoreAttributeData(msg, EventType.Attribute);
        }
        public async Task StoreAttributeData(PlayloadData msg, EventType _event)
        {
            bool orderedData = _event == EventType.Attribute && SonnetDbWriteRecovery.IsEnabled;
            bool lifecycleWrite = false;
            bool storageCompleted = false;
            try
            {
                using (var _scope = _scopeFactor.CreateScope())
                {
                    using (var _dbContext = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                    {
                        DeviceAttributeTarget? device;
                        using (SonnetMqProcessingMetrics.Measure(_event == EventType.Attribute ? SonnetMqProcessingMetrics.AttributeDeviceLookup : null))
                        {
                            device = await _dbContext.Device.Where(d => d.Id == msg.DeviceId)
                                .Select(d => new DeviceAttributeTarget(d.Id, d.Name, d.TenantId, d.Deleted)).FirstOrDefaultAsync();
                        }
                        if (device != null)
                        {
                            // 连接和活动事件也会写入两个服务器属性。保留原时间语义，仅对明确未创建的会话退避。
                            lifecycleWrite = SonnetDbWriteRecovery.IsEnabled
                                && _event is EventType.Activity or EventType.Inactivity or EventType.Connected or EventType.Disconnected
                                && _dbContext.Database.ProviderName == "SonnetDB.EntityFrameworkCore";
                            var dc = msg.ToDictionary();
                            if (orderedData && dc.Count == 0)
                                return;

                            (int ret, Dictionary<string, Exception> exceptions) result2;
                            using (SonnetMqProcessingMetrics.BeginStorage(_event == EventType.Attribute ? SonnetMqProcessingMetrics.AttributeSaveChanges : null))
                            {
                                if (orderedData && msg.DataSide == DataSide.ClientSide
                                    && _scope.ServiceProvider.GetService<QueuedAttributeDeltaCache>() is { } cache
                                    && _dbContext.Database.ProviderName == "SonnetDB.EntityFrameworkCore"
                                    && msg.HasExplicitTimestamp && msg.DataCatalog == DataCatalog.AttributeData
                                    && msg.MsgBody.Count <= 1024 && !dc.Keys.Any(DataExtension.IsReservedCollectionConfigurationKey))
                                {
                                    if (device.Deleted || device.TenantId.GetValueOrDefault() == Guid.Empty)
                                        throw new InvalidOperationException("不能核验差量属性设备归属。");
                                    if (!await cache.SaveAsync(_dbContext, device.TenantId.Value, new[] { msg },
                                        DeltaWriter(_scope.ServiceProvider),
                                        SonnetDbWriteRecovery.DispatchToken))
                                        throw new InvalidDataException("单条属性超出差量更新范围，保留原位点。");
                                    result2 = (0, null);
                                }
                                else
                                    result2 = await _dbContext.SaveAsync<AttributeLatest>(
                                    dc, device.Id, msg.DataSide, orderedData ? msg.ts : null,
                                    (orderedData || lifecycleWrite) && _dbContext.Database.ProviderName == "SonnetDB.EntityFrameworkCore"
                                        ? context => SonnetDbWriteRecovery.SaveQueuedAttributesAsync(
                                            context.SaveChangesAsync, _logger, SonnetDbWriteRecovery.DispatchToken)
                                        : null);
                            }
                            storageCompleted = true;
                            if (lifecycleWrite && result2.exceptions is { Count: > 0 })
                                throw new AggregateException("连接或活动属性未完整保存。", result2.exceptions.Values);
                            result2.exceptions?.ToList().ForEach(ex =>
                            {
                                _logger.LogError($"{ex.Key} {ex.Value} {JsonObjectSerializer.Serialize(msg.MsgBody[ex.Key])}");
                            });
                            if (_event != EventType.None)
                            {
                                using var timing = SonnetMqProcessingMetrics.Measure(_event == EventType.Attribute ? SonnetMqProcessingMetrics.AttributeRules : null);
                                await RunRules(msg.DeviceId, dc.ToDynamic(), _event);
                            }
                        }
                        else if (orderedData)
                        {
                            throw new InvalidOperationException("属性消息对应的设备不存在。");
                        }
                    }
                }
            }
            catch (Exception ex) when (storageCompleted && SonnetDbWriteRecovery.WasRejected(ex))
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
            catch (Exception ex) when (lifecycleWrite && !SonnetDbWriteRecovery.ShouldPropagate(ex))
            {
                // 结果不明时绝不能吞掉错误并推进对应订阅，也不能当作普通格式错误重投外部动作。
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
            catch (DbUpdateException due) when (!orderedData && !SonnetDbWriteRecovery.ShouldPropagate(due))
            {
                var dc = msg.ToDictionary();
                string json = JsonObjectSerializer.Serialize(dc);
                _logger.LogError(due, "StoreAttributeData DbUpdateException:" + due.InnerException?.Message + Environment.NewLine + json + Environment.NewLine);
            }
            catch (Exception ex) when (!orderedData && !SonnetDbWriteRecovery.ShouldPropagate(ex))
            {
                var dc = msg.ToDictionary();
                string json = JsonObjectSerializer.Serialize(dc);
                _logger.LogError(ex, "StoreAttributeData:" + ex.Message + Environment.NewLine + json + Environment.NewLine);
            }
        }

        private sealed record DeviceAttributeTarget(Guid Id, string Name, Guid? TenantId, bool Deleted);

        /// <summary>仅在数据库明确拒绝创建事务时重试原候选，不重写时钟文件、缓存或规则。</summary>
        private IQueuedAttributeDeltaWriter DeltaWriter(IServiceProvider services) =>
            new AdmittedWriter(services.GetRequiredService<IQueuedAttributeDeltaWriter>(), _logger);

        private sealed class AdmittedWriter(IQueuedAttributeDeltaWriter writer, ILogger logger) : IQueuedAttributeDeltaWriter
        {
            public Task<int> UpsertAsync(ApplicationDbContext context, IReadOnlyList<QueuedAttributeDelta> rows,
                System.Threading.CancellationToken token)
                => SonnetDbWriteRecovery.SaveQueuedAttributesAsync(
                    ct => writer.UpsertAsync(context, rows, ct), logger, token);
        }

        private enum AttributeBatchOutcome { NotEligible, Saved, SerializationConflict }

        /// <summary>
        /// 一次保存同租户不同设备的无规则属性。仅在水位事务确定回滚后，以新上下文重查原批一次。
        /// 返回 false 时没有已提交的写入，可以按原顺序逐条处理。未知结果始终上抛。
        /// </summary>
        internal async Task<bool> TryStoreAttributesAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            if (!SonnetDbWriteRecovery.IsEnabled || messages.Count is < 2 or > 16
                || _eventBusOption.HasNoAttributeRulesAsync is not { } noRules
                || messages.Any(m => m.DeviceId == Guid.Empty || !m.HasExplicitTimestamp
                    || m.DataCatalog != DataCatalog.AttributeData || m.MsgBody is not { Count: > 0 and <= 64 }))
                return false;

            var devices = messages.Select(m => m.DeviceId).Distinct().ToArray();
            if (devices.Length != messages.Count)
                return false;
            using var deadline = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(SonnetDbWriteRecovery.DispatchToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(150));
            var outcome = await SaveAttributeBatchAsync(messages, devices, noRules, true, deadline.Token);
            if (outcome != AttributeBatchOutcome.SerializationConflict)
                return outcome == AttributeBatchOutcome.Saved;

            // 上次事务和跟踪上下文已释放。不能重用预读实体或旧的权限、规则、字段决定。
            deadline.Token.ThrowIfCancellationRequested();
            _logger.LogWarning("SonnetMQ 属性水位事务已因 table_serialization_conflict 回滚，按原顺序重新核验并使用普通批量保存一次。");
            return await SaveAttributeBatchAsync(messages, devices, noRules, false, deadline.Token) == AttributeBatchOutcome.Saved;
        }

        /// <summary>每次使用独立作用域核对设备、规则和逐键时间。普通保存不产生再次回退的信号。</summary>
        private async Task<AttributeBatchOutcome> SaveAttributeBatchAsync(IReadOnlyCollection<PlayloadData> messages,
            Guid[] devices, Func<IReadOnlyCollection<PlayloadData>, Task<bool>> noRules, bool allowWatermarks,
            System.Threading.CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            using var scope = _scopeFactor.CreateScope();
            var context = scope.ServiceProvider.GetKeyedService<ApplicationDbContext>(typeof(AttributeLatest))
                ?? scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            if (context.Database.ProviderName != "SonnetDB.EntityFrameworkCore")
                return AttributeBatchOutcome.NotEligible;

            Guid tenant;
            using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.AttributeDeviceLookup))
            {
                var owners = await context.Device.AsNoTracking().Where(d => devices.Contains(d.Id) && !d.Deleted)
                    .Select(d => new { d.Id, d.TenantId }).ToListAsync(stop);
                if (owners.Count != devices.Length || !devices.ToHashSet().SetEquals(owners.Select(d => d.Id))
                    || owners[0].TenantId is null || owners[0].TenantId == Guid.Empty
                    || owners.Any(d => d.TenantId != owners[0].TenantId))
                    return AttributeBatchOutcome.NotEligible;
                tenant = owners[0].TenantId.Value;
            }
            using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.AttributeRules))
                if (!await noRules(messages))
                    return AttributeBatchOutcome.NotEligible;

            using var storage = SonnetMqProcessingMetrics.BeginStorage(SonnetMqProcessingMetrics.AttributeBatchSave);
            var started = Stopwatch.GetTimestamp();
            if (scope.ServiceProvider.GetService<QueuedAttributeDeltaCache>() is { } cache)
            {
                if (!await cache.SaveAsync(context, tenant, messages,
                    DeltaWriter(scope.ServiceProvider), stop))
                    return AttributeBatchOutcome.NotEligible;
                SonnetMqProcessingMetrics.AttributeBatchSave.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return AttributeBatchOutcome.Saved;
            }
            // SonnetDB 对可串行化读集按表核验版本，避免把无关设备的心跳写入纳入冲突范围。
            var watermarkWriter = allowWatermarks ? scope.ServiceProvider.GetService<IQueuedAttributeWatermarkWriter>() : null;
            var backoff = watermarkWriter == null ? null : scope.ServiceProvider.GetService<QueuedAttributeWatermarkBackoff>();
            var bypass = backoff?.ShouldBypass() == true;
            if (bypass)
                watermarkWriter = null;
            await using var transaction = watermarkWriter == null ? null : await BeginAttributeTransactionAsync(context, stop);
            var changes = new QueuedAttributeChanges(watermarkWriter != null);
            using (SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributePrepare))
            {
                if (!await context.PrepareQueuedAttributesAsync(messages, changes, stop))
                    return AttributeBatchOutcome.NotEligible;
            }
            using var timing = SonnetMqProcessingMetrics.MeasureStorage(SonnetMqProcessingMetrics.AttributeSaveChanges);
            using var commandTiming = SonnetMqProcessingMetrics.BeginAttributeSaveChanges();
            if (transaction == null)
            {
                await SonnetDbWriteRecovery.SaveQueuedAttributesAsync(context.SaveChangesAsync, _logger, stop);
                if (!allowWatermarks || bypass)
                    SonnetMqProcessingMetrics.RecordWatermarkBatch(bypass ? "bypass" : "fallback");
            }
            else
            {
                // 水位行在跟踪器中未标脏。先执行条件更新，再保存其他字段，任一失败均不提交。
                if (changes.Watermarks is { Count: > 0 } rows
                    && await watermarkWriter!.UpdateAsync(context, rows, stop) != rows.Count)
                    throw new DbUpdateConcurrencyException("同值属性水位更新行数不符，保留原消费位点。");
                await context.SaveChangesAsync(stop);
                try
                {
                    await transaction.CommitAsync(stop);
                }
                catch (Exception error) when (!stop.IsCancellationRequested && SonnetDbWriteRecovery.IsRejectedAttributeCommit(error))
                {
                    backoff?.RecordCommit(conflict: true);
                    SonnetMqProcessingMetrics.RecordWatermarkBatch("conflict");
                    return AttributeBatchOutcome.SerializationConflict;
                }
                backoff?.RecordCommit(conflict: false);
                SonnetMqProcessingMetrics.RecordWatermarkBatch("committed");
            }
            changes.RecordSaved();
            // 只计真正合并完成的保存，准备阶段退回逐条处理的尝试不进入小批样本。
            SonnetMqProcessingMetrics.AttributeBatchSave.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return AttributeBatchOutcome.Saved;
        }

        /// <summary>只在创建事务会话时允许准入重试，写入或提交结果未知时禁止重新执行。</summary>
        private async Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginAttributeTransactionAsync(
            ApplicationDbContext context, System.Threading.CancellationToken stop)
        {
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
            await SonnetDbWriteRecovery.SaveQueuedAttributesAsync(async token =>
            {
                transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, token);
                return 0;
            }, _logger, stop);
            return transaction!;
        }

        public async Task RunRules(Guid deviceId, object obj, EventType attribute)
        {
            var runRules = _eventBusOption.RunRules;
            if (runRules == null)
            {
                return;
            }

            if (SonnetDbWriteRecovery.IsEnabled && attribute is EventType.Telemetry or EventType.TelemetryArray or EventType.Attribute)
            {
                foreach (var handler in Delegate.EnumerateInvocationList(runRules))
                    await handler(deviceId, obj, attribute);
            }
            else
            {
                await runRules(deviceId, obj, attribute);
            }
        }

        public async Task OccurredAlarm(CreateAlarmDto alarmDto)
        {
            try
            {
                using (var _scope = _scopeFactor.CreateScope())
                {
                    using (var _dbContext = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                    {
                        var alm = await _dbContext.OccurredAlarm(alarmDto);
                        if (alm.Code == (int)ApiCode.Success && alm.Data != null)
                        {
                            alarmDto.warnDataId = alm.Data.Id;
                            alarmDto.CreateDateTime = alm.Data.AckDateTime;
                            if (alm.Data.Propagate)
                            {
                                await RunRules(alm.Data.OriginatorId, alarmDto, EventType.Alarm);
                            }
                        }
                        else
                        {
                            //如果设备通过网关创建， 当警告先来， 设备创建再后会出现此问题。
                            _logger.LogWarning($"处理{alarmDto.OriginatorName} 的告警{alarmDto.AlarmType} 错误:{alm.Code}-{alm.Msg}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"处理{alarmDto.OriginatorName} 的告警{alarmDto.AlarmType} 时遇到异常:{ex.Message}");

            }
        }

        /// <summary>
        /// 写入单条遥测消息，存储失败时由事件总线负责重试和死信处理。
        /// </summary>
        /// <param name="msg">设备遥测消息。</param>
        public async Task StoreTelemetryData(PlayloadData msg)
        {
            if (_receiptWriter is { } receiptWriter)
            {
                await StoreTelemetryDataBatch(new[] { msg });
                return;
            }
            (bool result, List<TelemetryData> telemetries) result;
            using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryStore))
            using (SonnetMqProcessingMetrics.BeginStorage(SonnetMqProcessingMetrics.TelemetryStore))
            {
                try
                {
                    result = await _storage.StoreTelemetryAsync(msg);
                }
                catch (Exception ex) when (SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.Partial)
                {
                    throw SonnetDbWriteRecovery.AfterTelemetryStorageWrites(ex);
                }
            }
            if (!result.result)
            {
                throw new InvalidOperationException($"Telemetry storage failed. DeviceId={msg.DeviceId}");
            }

            if (_storage is SonnetDBStorage && SonnetDBStorage.HasOnlyEmptyMetrics(msg))
                return;
            using var rules = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryRules);
            var data = from t in result.telemetries
                       select new TelemetryDataDto() { DateTime = t.DateTime, DataType = t.Type, KeyName = t.KeyName, Value = t.ToObject() };
            var array = data.ToList();
            ExpandoObject exps = array.ToDynamic();
            await RunTelemetryRulesAfterStorageAsync(msg.DeviceId, exps, array);
        }

        /// <summary>写入遥测批次。可定位的字段冲突只允许完成已持久化前缀的规则。</summary>
        public async Task StoreTelemetryDataBatch(IReadOnlyCollection<PlayloadData> messages)
        {
            if (messages.Count == 0)
            {
                return;
            }

            if (_receiptWriter is { } receiptWriter)
            {
                var ordered = messages.ToArray();
                SonnetDbReceiptWindow window;
                using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryStore))
                using (SonnetMqProcessingMetrics.BeginStorage(SonnetMqProcessingMetrics.TelemetryStore))
                {
                    window = await receiptWriter.WriteAsync(
                        ordered, SonnetDbWriteRecovery.IsEnabled, SonnetDbWriteRecovery.DispatchToken);
                }
                var confirmed = Math.Clamp(window.Confirmed, 0, ordered.Length);
                if (confirmed != 0)
                    await RunStoredTelemetryBatchRulesAsync(confirmed == ordered.Length ? ordered : ordered[..confirmed], window);
                if (window.Failure is { } failure)
                {
                    // 队首明确失败时前缀为空，仍需允许订阅端按该条消息处理冲突。
                    failure.PrefixCompleted = true;
                    throw failure;
                }
                if (confirmed != ordered.Length)
                    throw SonnetDbWriteRecovery.AfterTelemetryStorageWrites(
                        new SonnetDbReceiptPendingException(confirmed));
                return;
            }

            try
            {
                using var duration = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryStore);
                using var scope = SonnetMqProcessingMetrics.BeginStorage(SonnetMqProcessingMetrics.TelemetryStore);
                var storeResult = await _storage.StoreTelemetryBatchAsync(messages);
                if (!storeResult.Result)
                    throw new InvalidOperationException($"Telemetry batch storage failed. MessageCount={storeResult.MessageCount}");
            }
            catch (TelemetryFieldConflictException ex) when (SonnetDbWriteRecovery.IsEnabled
                && messages is IReadOnlyList<PlayloadData> ordered
                && (uint)ex.MessageIndex < (uint)ordered.Count
                && ordered[ex.MessageIndex].DeviceId == ex.DeviceId)
            {
                if (ex.MessageIndex > 0)
                    await RunStoredTelemetryBatchRulesAsync(messages.Take(ex.MessageIndex).ToArray());
                ex.PrefixCompleted = true;
                throw;
            }
            catch (Exception ex) when (SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.Partial)
            {
                throw SonnetDbWriteRecovery.AfterTelemetryStorageWrites(ex);
            }
            await RunStoredTelemetryBatchRulesAsync(messages);
        }

        /// <summary>只为已写入的连续前缀检查规则绑定。逐点回执路径还要持久化无绑定决定，避免重投后补跑新规则。</summary>
        private async Task RunStoredTelemetryBatchRulesAsync(IReadOnlyCollection<PlayloadData> messages,
            SonnetDbReceiptWindow? window = null)
        {
            var queued = SonnetDbWriteRecovery.IsEnabled && _eventBusOption.EventBus == EventBusFramework.SonnetMQ;
            var stop = SonnetDbWriteRecovery.DispatchToken;
            // 此处只接收已获写入确认的连续前缀。按消息分开，不能把同一设备的有效消息也跳过。
            if ((window != null || _storage is SonnetDBStorage) && messages.Any(SonnetDBStorage.HasOnlyEmptyMetrics))
            {
                var empty = messages.Where(SonnetDBStorage.HasOnlyEmptyMetrics).ToArray();
                if (window != null)
                {
                    try
                    {
                        await _receiptWriter!.RecordNoRulesAsync(window, empty, stop);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        throw SonnetDbWriteRecovery.AfterTelemetryRulesRejected(ex);
                    }
                }
                if (empty.Length == messages.Count)
                    return;
                messages = messages.Where(m => !SonnetDBStorage.HasOnlyEmptyMetrics(m)).ToArray();
            }
            var confirmed = messages;
            var hasNoRules = _eventBusOption.HasNoTelemetryRulesAsync;
            var select = _eventBusOption.SelectTelemetryRuleMessagesAsync;
            if ((window == null || queued) && (select != null || hasNoRules != null))
            {
                using var check = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryRuleCheck);
                try
                {
                    if (select != null)
                        messages = await select(messages);
                    else if (await hasNoRules!(messages))
                        messages = Array.Empty<PlayloadData>();
                    stop.ThrowIfCancellationRequested();
                }
                catch (Exception ex) when (SonnetDbWriteRecovery.IsTransientDatabaseError(ex)
                    || SonnetDbWriteRecovery.WasRejected(ex))
                {
                    // 存储已确认。数据库仍不可用时，逐条回调会先提交 started，阻止后续安全重投。
                    throw SonnetDbWriteRecovery.AfterTelemetryRulesRejected(ex);
                }
                catch (Exception ex) when (window != null && !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "逐点回执规则预查未完成，保留已确认前缀的逐条回调。");
                    messages = confirmed;
                }
            }

            if (window == null && messages.Count == 0)
                return;
            using var rules = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryRules);
            var concurrency = queued ? _eventBusOption.TelemetryRuleConcurrency : 1;
            try
            {
                if (window == null)
                {
                    await TelemetryRuleDispatcher.RunAsync(messages, concurrency, RunStoredTelemetryRulesAsync, stop);
                    return;
                }

                var writer = _receiptWriter!;
                if (messages.Count == 0)
                {
                    await writer.RecordNoRulesAsync(window, confirmed as IReadOnlyList<PlayloadData> ?? confirmed.ToArray(), stop);
                    return;
                }
                if (!ReferenceEquals(messages, confirmed))
                {
                    // 仅接受按设备筛选的原始子序列。遇到陌生消息、缺项或重排就恢复完整前缀。
                    var devices = messages.Select(m => m.DeviceId).ToHashSet();
                    if (confirmed.Where(m => devices.Contains(m.DeviceId)).SequenceEqual(messages))
                    {
                        if (messages.Count < confirmed.Count)
                            await writer.RecordNoRulesAsync(window, confirmed.Where(m => !devices.Contains(m.DeviceId)).ToArray(), stop);
                    }
                    else
                        messages = confirmed;
                }
                await TelemetryRuleDispatcher.RunAsync(messages, concurrency, message =>
                {
                    var run = queued ? _eventBusOption.BindReceiptRules(new TelemetryRuleSource(
                        window.Tenants[message.DeviceId]!.Value, message.DeviceId, message.IngestionKey)) : null;
                    return writer.RunRulesOnceAsync(window, message, () => RunStoredTelemetryRulesAsync(message, run), stop);
                }, stop);
            }
            catch (Exception ex) when ((window != null || concurrency > 1) && !stop.IsCancellationRequested)
            {
                // 其他设备可能已经产生外部副作用。不能将规则中的存储异常当作原始批次存储失败重放。
                throw SonnetDbWriteRecovery.AfterTelemetryRulesRejected(ex);
            }
        }

        /// <summary>同一消息的对象和数组两类规则按原顺序执行。</summary>
        private Task RunStoredTelemetryRulesAsync(PlayloadData msg)
            => RunStoredTelemetryRulesAsync(msg, null);

        /// <summary>按原指标名生成两种规则输入，SonnetDB 省略的空字符串也不派发给规则。</summary>
        private Task RunStoredTelemetryRulesAsync(PlayloadData msg, EventBusOption.RunRulesEventHander? run)
        {
            var values = msg.ToDictionary();
            var rows = new List<TelemetryDataDto>(values.Count);
            var skipBlank = _receiptWriter != null || _storage is SonnetDBStorage;
            foreach (var pair in values)
            {
                if (skipBlank && pair.Value is string text && string.IsNullOrWhiteSpace(text))
                    continue;
                var point = new TelemetryData { DateTime = msg.ts, DeviceId = msg.DeviceId, KeyName = pair.Key, DataSide = msg.DataSide };
                point.FillKVToMe(pair);
                rows.Add(new TelemetryDataDto { DateTime = point.DateTime, DataType = point.Type, KeyName = point.KeyName, Value = point.ToObject() });
            }
            return RunTelemetryRulesAfterStorageAsync(msg.DeviceId, rows.ToDynamic(), rows, run);
        }

        /// <summary>执行已完成存储的遥测规则。规则阶段的写入门禁不能触发整条消息重写。</summary>
        private async Task RunTelemetryRulesAfterStorageAsync(Guid deviceId, ExpandoObject values, List<TelemetryDataDto> rows,
            EventBusOption.RunRulesEventHander? run = null)
        {
            try
            {
                run ??= RunRules;
                await run(deviceId, values, EventType.Telemetry);
                await run(deviceId, rows, EventType.TelemetryArray);
            }
            catch (Exception ex) when (SonnetDbWriteRecovery.IsTransientDatabaseError(ex)
                || SonnetDbWriteRecovery.WasRejected(ex))
            {
                throw SonnetDbWriteRecovery.AfterTelemetryRulesRejected(ex);
            }
        }

        public async Task DeleteDevice(Guid deviceId)
        {
            await RunRules(deviceId, new object(), EventType.DeleteDevice);
        }
        public async Task CreateDevice(Guid deviceId)
        {
            await RunRules(deviceId, new object(), EventType.CreateDevice);
        }

        public async Task Active(Guid devid, ActivityStatus activity, DateTime? eventTimeUtc = null)
        {
            var statusTimeUtc = NormalizeEventTimeUtc(eventTimeUtc);
            var msg = new PlayloadData();
            msg.DeviceId = devid;
            msg.DataCatalog = DataCatalog.AttributeData;
            msg.DataSide = DataSide.ServerSide;
            msg.MsgBody = new Dictionary<string, object>();
            msg.MsgBody.Add(activity == ActivityStatus.Activity ? Constants._LastActivityDateTime : Constants._InactivityAlarmDateTime, statusTimeUtc);
            msg.MsgBody.Add(Constants._Active, activity == ActivityStatus.Activity);
            await StoreAttributeData(msg, activity == ActivityStatus.Activity ? EventType.Activity : EventType.Inactivity);
        }

        public async Task Connect(Guid devid, ConnectStatus devicestatus)
        {
            var msg = new PlayloadData();
            msg.DeviceId = devid;
            msg.DataCatalog = DataCatalog.AttributeData;
            msg.DataSide = DataSide.ServerSide;
            msg.MsgBody = new Dictionary<string, object>();
            msg.MsgBody.Add(Constants._Connected, devicestatus == ConnectStatus.Connected);
            msg.MsgBody.Add(devicestatus == ConnectStatus.Connected ? Constants._LastConnectDateTime : Constants._LastDisconnectDateTime, DateTime.UtcNow);
            await StoreAttributeData(msg, devicestatus == ConnectStatus.Connected ? EventType.Connected : EventType.Disconnected);
        }

        private static DateTime NormalizeEventTimeUtc(DateTime? eventTimeUtc)
        {
            if (eventTimeUtc is not { } value || value == DateTime.MinValue)
            {
                return DateTime.UtcNow;
            }

            return value.Kind == DateTimeKind.Utc
                ? value
                : value.ToUniversalTime();
        }



    }
}
