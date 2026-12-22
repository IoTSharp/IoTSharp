using System.Text;
using System.Text.Json;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using IoTSharp.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Data.Mq;

namespace IoTSharp.EventBus.SonnetMQ;

public sealed class SonnetMqEventBusWorker : BackgroundService
{
    private const string TelemetryIngestionKeyPrefix = "sonnetmq:telemetry:";
    private readonly SndbMqClient _client;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SonnetMqEventBusWorker> _logger;
    private readonly SonnetMqEventBusOptions _options;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly CancellationTokenSource _drainDeadline = new();
    private int _draining;
    private readonly Dictionary<string, long> _retired = new(StringComparer.Ordinal);
    private long _nextLayoutProbe;

    public SonnetMqEventBusWorker(
        SndbMqClient client,
        IServiceScopeFactory scopeFactory,
        IOptions<SonnetMqEventBusOptions> options,
        ILogger<SonnetMqEventBusWorker> logger,
        IHostApplicationLifetime? lifetime = null)
    {
        _client = client;
        _lifetime = lifetime;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        SonnetMqEventBusTopics.ValidateCount(_options.DataPartitions);
        SonnetMqEventBusTopics.ValidateCount(_options.PreviousDataPartitions);
        if (_options.DataPartitions > 1 && (_options.TelemetryPreviewOffset != null
            || _options.TelemetryReconcileStartOffset != null))
            throw new InvalidOperationException("单主题预览和对账不能用于分区主题。");
        if (_options.TelemetryPreviewOffset is long preview
            ? !_options.PauseTelemetryConsumption || preview < 0 || _options.TelemetryPreviewCount is < 1 or > 1000
                || preview > long.MaxValue - _options.TelemetryPreviewCount
            : _options.TelemetryPreviewCount != 0)
            throw new InvalidOperationException("遥测核验预览需要暂停消费、非负起点和 1 至 1000 条消息。");
        if (_options.PauseTelemetryConsumption &&
            (_options.TelemetryReconcileStartOffset.HasValue || _options.TelemetryReconcileCount != 0))
            throw new InvalidOperationException("暂停遥测消费与启动对账不能同时启用。");
        if (_options.TelemetryReconcileStartOffset is long start
            ? start < 0 || _options.TelemetryReconcileCount is < 1 or > 1000 || start > long.MaxValue - _options.TelemetryReconcileCount
            : _options.TelemetryReconcileCount != 0)
            throw new InvalidOperationException("主遥测对账需要非负起点和 1 至 1000 条已核对的消息。");
        if (_options.PauseTelemetryConsumption)
            _options.Health.PauseTelemetry();
        _logger = logger;
    }

    /// <summary>切换到新布局前验证旧组已排空、新组已显式建立、每个遥测组均启用了收件箱。
    /// 管理员必须先停止旧发布者。这里只读取状态，绝不自动设置位点、建组或复制积压。</summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.DataPartitions > 1 || _options.PreviousDataPartitions > 1)
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            time.CancelAfter(TimeSpan.FromSeconds(30));
            using var scope = _scopeFactory.CreateScope();
            var writer = scope.ServiceProvider.GetService<SonnetDbReceiptWriter>();
            if (writer?.UsesServerInbox != true || scope.ServiceProvider.GetService<ISubscriber>() is not SonnetMqSubscriber)
                throw new InvalidOperationException("独立主题需要原生收件箱和内置订阅处理器。");
            await VerifyRecoveryQueueEmptyAsync(time.Token);
            if (_options.PreviousDataPartitions != _options.DataPartitions)
                await ValidateLayoutAsync(new SonnetMqEventBusOptions { DataPartitions = _options.PreviousDataPartitions },
                    writer, true, time.Token);
            await ValidateLayoutAsync(_options, writer, false, time.Token);
            _nextLayoutProbe = Environment.TickCount64 + 30_000;
        }
        await base.StartAsync(cancellationToken);
    }

    private async Task ValidateLayoutAsync(SonnetMqEventBusOptions layout, SonnetDbReceiptWriter writer,
        bool requireDrained, CancellationToken token)
    {
        foreach (var source in SonnetMqEventBusTopics.GetSubscriptions(layout))
        {
            if (source.Kind is not (SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.AttributeData))
                continue;
            token.ThrowIfCancellationRequested();
            var stats = await _client.GetStatsAsync(source.Topic, token).WaitAsync(token);
            if (!stats.ConsumerOffsets.TryGetValue(_options.ConsumerGroup, out long next)
                || stats.MessageCount < 0 || stats.MessageCount > stats.NextOffset
                || next < stats.NextOffset - stats.MessageCount || next > stats.NextOffset
                || requireDrained && next != stats.NextOffset)
                throw new InvalidOperationException($"主题 {source.Topic} 原组缺失、位点越界或旧布局没有排空。");
            if (source.Kind == SonnetMqEventKinds.TelemetryData)
                await writer.ReconcileConsumerAsync(source.Topic, _options.ConsumerGroup, next, token);
            if (requireDrained)
                _retired.Add(source.Topic, next);
        }
    }

    /// <summary>每 30 秒由一个活跃消费分区复核原组，最多 16 个主题。旧端重新写入后停止新数据流，保留双方位点。</summary>
    private async Task<bool> LayoutStillActiveAsync(CancellationToken token)
    {
        if (_options.RetiredLayoutChanged)
            return false;
        long due = Interlocked.Read(ref _nextLayoutProbe);
        var now = Environment.TickCount64;
        if (_retired.Count == 0 || now < due || Interlocked.CompareExchange(ref _nextLayoutProbe, now + 30_000, due) != due)
            return true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        foreach (var (topic, expected) in _retired)
        {
            var stats = await _client.GetStatsAsync(topic, deadline.Token).WaitAsync(deadline.Token);
            if (stats.NextOffset == expected && stats.ConsumerOffsets.TryGetValue(_options.ConsumerGroup, out long next)
                && next == expected)
                continue;
            _options.RetiredLayoutChanged = true;
            _logger.LogCritical("旧布局位点变化，停止新布局接入与拉取。Topic={Topic}, expected={Expected}, actual={Actual}",
                topic, expected, stats.NextOffset);
            return false;
        }
        return true;
    }

    /// <summary>宿主通知和服务停止共用首个停止时间，后续信号不能延长排空期限。</summary>
    private void BeginDrain()
    {
        if (Interlocked.Exchange(ref _draining, 1) == 0)
            _drainDeadline.CancelAfter(TimeSpan.FromSeconds(12));
    }

    /// <summary>立即停止新拉取，允许在途批次按原路径完成。宿主先到期时同步中断排空。</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        BeginDrain();
        using var abort = cancellationToken.Register(_drainDeadline.Cancel);
        await base.StopAsync(_drainDeadline.Token);
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        base.Dispose();
        if (!_drainDeadline.IsCancellationRequested)
            _drainDeadline.Cancel();
        _drainDeadline.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stopPull = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lifetime?.ApplicationStopping ?? default);
        using var drain = stopPull.Token.Register(BeginDrain);
        // ASP.NET Core 在 Startup.Configure 中挂接规则处理器。后台服务可能先启动，
        // 在宿主就绪之前不能读取消息，否则会使用未初始化的规则委托或直接拒绝启动对账。
        if (_lifetime is { } lifetime && !lifetime.ApplicationStarted.IsCancellationRequested)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(TimeSpan.FromMinutes(5), stopPull.Token);
        }
        using var writes = (_options.ProcessingDiagnosticsSeconds > 0 || _options.ContinuousDiagnosticsHours > 0)
            && _logger.IsEnabled(LogLevel.Information)
            ? new SonnetDbWriteWindow() : null;
        var diagnostics = SonnetMqProcessingLog.RunAsync(_logger, _options, _client, stopPull.Token, writes);
        var workers = SonnetMqEventBusTopics.GetSubscriptions(_options)
            .Select(subscription => ObserveSubscriptionAsync(subscription, stopPull.Token))
            .ToArray();

        await Task.WhenAll(workers.Append(diagnostics));
    }

    /// <summary>单个订阅退出时立即标记就绪状态，避免其余长驻任务掩盖停止。禁止自动重放未确认消息。</summary>
    private async Task ObserveSubscriptionAsync(SonnetMqSubscription subscription, CancellationToken stoppingToken)
    {
        // 暂停时不进入订阅循环。显式请求预览时只检查主队列，恢复主题保持原位。
        if (_options.PauseTelemetryConsumption &&
            subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery)
        {
            _logger.LogWarning("SonnetMQ 已按配置主动暂停订阅 {Kind}，保留原消费位点。", subscription.Kind);
            if (subscription.Kind == SonnetMqEventKinds.TelemetryData && _options.TelemetryPreviewOffset is long start)
                await PreviewTelemetryAsync(subscription, start, stoppingToken);
            return;
        }

        try
        {
            await RunSubscriptionWorkerAsync(subscription, stoppingToken, _drainDeadline.Token);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 退避中的取消也会从异常处理块传到此处，保留未确认位点。
        }
        finally
        {
            if (!stoppingToken.IsCancellationRequested)
                _options.Health.Halt(_options.DataPartitions > 1 ? subscription.Topic : subscription.Kind);
        }
    }

    /// <summary>暂停期间只读检查指定连续区间。不创建消费组，不进入消息分发或确认路径。</summary>
    private async Task PreviewTelemetryAsync(SonnetMqSubscription subscription, long start, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var count = _options.TelemetryPreviewCount;
        string stage = "position";
        try
        {
            async Task CheckOffsetAsync()
            {
                var stats = await _client.GetStatsAsync(subscription.Topic, token);
                if (!stats.ConsumerOffsets.TryGetValue(_options.ConsumerGroup, out var next) || next != start
                    || stats.NextOffset < start + count || stats.MessageCount < 0 || stats.MessageCount > stats.NextOffset
                    || stats.NextOffset - stats.MessageCount > start)
                    throw new InvalidDataException();
            }

            await CheckOffsetAsync();
            stage = "input";
            var messages = await _client.PullAsync(subscription.Topic, _options.ConsumerGroup, count, token);
            if (messages.Count != count || _options.TelemetryBatchMaxBytes > 0
                && messages.Sum(m => (long)m.Payload.Length) > _options.TelemetryBatchMaxBytes)
                throw new InvalidDataException();
            var payloads = new PlayloadData[count];
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var message = messages[i];
                if (message.Offset != start + i || message.Topic != subscription.Topic
                    || message.Payload is not { Length: > 0 and <= 1048576 })
                    throw new InvalidDataException();
                using var json = JsonDocument.Parse(message.Payload);
                if (!json.RootElement.TryGetProperty("ts", out var time) || !time.TryGetDateTime(out _))
                    throw new InvalidDataException();
                payloads[i] = ReadTelemetryData(subscription, message);
            }
            stage = "pipeline";
            using var scope = _scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            using var recovery = SonnetDbWriteRecovery.Enable(token);
            if (services.GetRequiredService<ISubscriber>() is not SonnetMqSubscriber
                || services.GetService<SonnetDbReceiptWriter>() != null
                || services.GetRequiredService<IStorage>() is not SonnetDBStorage storage
                || services.GetRequiredService<EventBusOption>().HasNoTelemetryRulesAsync is not { } noRules)
                throw new InvalidOperationException();
            stage = "storage";
            if (!await storage.VerifyStoredBatchAsync(payloads, token))
                throw new InvalidDataException();
            stage = "rules";
            if (!await noRules(payloads))
                throw new InvalidDataException();
            stage = "position_after";
            await CheckOffsetAsync();
            _options.Health.ReportPreview(true);
            _logger.LogWarning("SonnetMQ preview verified start={Start} count={Count} rules=empty ack=none", start, count);
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
            _options.Health.ReportPreview(false);
            _logger.LogWarning("SonnetMQ preview incomplete start={Start} count={Count} stage={Stage} ack=none", start, count, stage);
        }
    }

    /// <summary>停止拉取后只收尾已有派发和正常产生的待确认位点。排空期限不授权确认未知结果。</summary>
    private async Task RunSubscriptionWorkerAsync(SonnetMqSubscription subscription, CancellationToken stopPull,
        CancellationToken stoppingToken)
    {
        int recoveryDelaySeconds = 1;
        bool telemetry = subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery;
        using var receiptScope = telemetry ? _scopeFactory.CreateScope() : null;
        var writer = receiptScope?.ServiceProvider.GetService<SonnetDbReceiptWriter>();
        var receipts = subscription.Kind == SonnetMqEventKinds.TelemetryData ? writer : null;
        var progress = new SubscriptionProgress { UsesServerInbox = writer?.UsesServerInbox == true };
        while (!stoppingToken.IsCancellationRequested)
        {
            bool confirming = progress.PendingAck.HasValue;
            try
            {
                // ACK 响应丢失时先核实消费组位点，不重新写入或执行规则。
                if (progress.PendingAck is long offset)
                {
                    long next;
                    if (receipts?.UsesServerInbox == true)
                    {
                        // 收件箱在同一个服务端调用内校验连续处理证明、持久化 MQ 位点并归档。
                        using var timing = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryAck);
                        if (progress.Completion is { } complete)
                            await complete(stoppingToken);
                        else
                            await receipts.AcknowledgeThroughAsync(subscription.Topic, offset, stoppingToken);
                        progress.Completion = null;
                        next = checked(offset + 1);
                    }
                    else
                        next = await AckAsync(subscription, progress, offset, stoppingToken);
                    progress.PendingAck = null;
                    confirming = false;
                    progress.DeliveryActive = false;
                    if (next != offset + 1)
                    {
                        _logger.LogCritical(
                            "SonnetMQ subscription halted for reconciliation. Topic={Topic}, expectedOffset={ExpectedOffset}, confirmedOffset={ConfirmedOffset}.",
                            subscription.Topic, offset + 1, next);
                        return;
                    }
                    progress.NextOffset = next;
                    progress.GroupObserved = true;
                    if (receipts != null && !receipts.UsesServerInbox)
                    {
                        // 队列已经明确确认。账本维护异常必须停止该订阅，不能 NACK、重写或误报为 ACK 失败。
                        try
                        {
                            await receipts.AcknowledgeThroughAsync(subscription.Topic, offset, stoppingToken);
                        }
                        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                        {
                            _logger.LogCritical(ex, "SonnetMQ 已确认主队列，账本维护失败，停止订阅。offset={Offset}.", offset);
                            return;
                        }
                    }
                    progress.RecordAcknowledged(subscription.Kind, offset);
                    progress.ActiveMessages = null;
                }

                if (progress.Halted || stopPull.IsCancellationRequested)
                    return;
                if (subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.AttributeData
                    && _retired.Count != 0 && !await LayoutStillActiveAsync(stopPull))
                    return;

                if (progress.NextOffset is null)
                {
                    var stats = await _client.GetStatsAsync(subscription.Topic, stopPull);
                    bool registered = stats.ConsumerOffsets.TryGetValue(_options.ConsumerGroup, out long groupNext);
                    long earliest = stats.NextOffset - stats.MessageCount;
                    if (earliest < 0 || registered && (groupNext < earliest || groupNext > stats.NextOffset)
                        || !registered && (progress.GroupObserved || receipts?.UsesServerInbox == true))
                    {
                        _logger.LogCritical("SonnetMQ 消费组位点缺失或超出范围，停止订阅。Topic={Topic}.", subscription.Topic);
                        return;
                    }
                    if (receipts?.UsesServerInbox == true)
                    {
                        try
                        {
                            await VerifyRecoveryQueueEmptyAsync(stopPull);
                            await receipts.ReconcileConsumerAsync(subscription.Topic, _options.ConsumerGroup,
                                registered ? groupNext : null, stopPull);
                        }
                        catch (Exception ex) when (!stopPull.IsCancellationRequested)
                        {
                            _logger.LogCritical(ex, "SonnetMQ 启动核验失败，保留主遥测位点。");
                            return;
                        }
                    }
                    progress.GroupObserved = registered;
                    progress.NextOffset = registered ? groupNext : earliest;
                    if (progress.ConflictOffset is long rejected && progress.NextOffset != rejected
                        && progress.NextOffset != rejected + 1)
                    {
                        _logger.LogCritical("SonnetMQ unexpected position after an unconfirmed NACK. Topic={Topic}, rejected={Rejected}, next={Next}.",
                            subscription.Topic, rejected, progress.NextOffset);
                        return;
                    }
                }

                stopPull.ThrowIfCancellationRequested();
                bool processed = await PullAndDispatchAsync(subscription, progress, stopPull, stoppingToken);
                recoveryDelaySeconds = 1;
                if (!processed)
                    await Task.Delay(Math.Max(1, _options.IdleDelayMilliseconds), stopPull);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested
                || stopPull.IsCancellationRequested && !progress.DeliveryActive && !confirming)
            {
                break;
            }
            catch (Exception ex) when (!confirming && ex.InnerException is SonnetDbReceiptPendingException
                && SonnetDbWriteRecovery.IsTelemetryStoragePartial(ex))
            {
                // 逐点回执有持久化身份。只允许从当前位点重拉并 GET 原批，不能转发后 ACK 或消耗死信次数。
                progress.DeliveryActive = false;
                progress.ActiveMessages = null;
                if (progress.ReceiptOffset != progress.DispatchOffset)
                {
                    progress.ReceiptOffset = progress.DispatchOffset;
                    progress.ReceiptRetries = 0;
                    progress.ReceiptStarted = Environment.TickCount64;
                }
                if (progress.ReceiptRetries >= 4 || Environment.TickCount64 - progress.ReceiptStarted >= 90_000)
                {
                    _logger.LogCritical("SonnetMQ 逐点回执持续未决，停止订阅并保留位点。Topic={Topic}, offset={Offset}.",
                        subscription.Topic, progress.DispatchOffset);
                    return;
                }
                int seconds = 1 << progress.ReceiptRetries++;
                _logger.LogWarning("SonnetMQ 等待原批次回执。Topic={Topic}, offset={Offset}, retryDelaySeconds={Seconds}.",
                    subscription.Topic, progress.DispatchOffset, seconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds), stopPull);
            }
            catch (Exception ex) when (!confirming && SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.Partial)
            {
                // 只有存储阶段的部分写入能按摄取键重试。规则可能已经产生外部副作用。
                if (!progress.UsesServerInbox && subscription.Kind == SonnetMqEventKinds.TelemetryRecovery
                    && SonnetDbWriteRecovery.IsTelemetryStoragePartial(ex))
                {
                    progress.DeliveryActive = false;
                    _logger.LogWarning(
                        ex,
                        "SonnetMQ recovery message remains parked after a partial write. Topic={Topic}, offset={Offset}.",
                        subscription.Topic,
                        progress.DispatchOffset);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, recoveryDelaySeconds)), stopPull);
                    recoveryDelaySeconds = Math.Min(30, recoveryDelaySeconds * 2);
                }
                else if (!progress.UsesServerInbox && subscription.Kind == SonnetMqEventKinds.TelemetryData
                    && SonnetDbWriteRecovery.IsTelemetryStoragePartial(ex)
                    && progress.ActiveMessages is { Count: > 0 } messages)
                {
                    await ParkTelemetryForRecoveryAsync(progress, messages, stoppingToken);
                }
                else
                {
                    _logger.LogCritical(
                        ex,
                        "SonnetMQ subscription halted for reconciliation. Topic={Topic}, firstUnconfirmedOffset={Offset}, error={Error}.",
                        subscription.Topic,
                        progress.DispatchOffset,
                        ex.InnerException?.GetType().Name ?? SonnetDbWriteRecovery.Partial);
                    progress.Halted = true;
                }
            }
            catch (Exception ex) when (!confirming && SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.Rejected)
            {
                if (SonnetDbWriteRecovery.IsTelemetryRulesRejected(ex))
                {
                    _logger.LogCritical(
                        ex,
                        "SonnetMQ subscription halted after storage completed but telemetry rules were rejected. Topic={Topic}, offset={Offset}.",
                        subscription.Topic,
                        progress.DispatchOffset);
                    progress.Halted = true;
                    continue;
                }

                progress.DeliveryActive = false;
                _logger.LogWarning(
                    "SonnetMQ kept the current consumer position while storage recovers. Topic={Topic}, error={Error}, retryDelaySeconds={RetryDelaySeconds}.",
                    subscription.Topic,
                    SonnetDbWriteRecovery.Required,
                    recoveryDelaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(recoveryDelaySeconds), stopPull);
                recoveryDelaySeconds = Math.Min(30, recoveryDelaySeconds * 2);
            }
            catch (Exception ex)
            {
                if (confirming)
                {
                    _logger.LogCritical(ex, "SonnetMQ ACK 未能核实，停止订阅，保留处理凭证。Topic={Topic}, offset={Offset}.",
                        subscription.Topic, progress.PendingAck);
                    return;
                }

                if (!progress.DeliveryActive)
                {
                    _logger.LogWarning(ex, "SonnetMQ pull or queue inspection failed. No message was rejected. topic={Topic}.", subscription.Topic);
                    await Task.Delay(250, stopPull);
                    continue;
                }

                // 未分类异常没有证明当前消息失败。只允许确认此前已完成的前缀。
                progress.Halted = true;
                _logger.LogCritical(ex, "SonnetMQ 消息处理结果未知，停止订阅。Topic={Topic}, offset={Offset}.",
                    subscription.Topic, progress.DispatchOffset);
            }
        }
    }

    /// <summary>服务端活动批次只由主订阅推进。历史恢复积压需核验原始身份后再切换。</summary>
    private async Task VerifyRecoveryQueueEmptyAsync(CancellationToken token)
    {
        var stats = await _client.GetStatsAsync(SonnetMqEventBusTopics.TelemetryRecovery, token);
        if (stats.MessageCount > stats.NextOffset || stats.ConsumerOffsets.GetValueOrDefault(_options.ConsumerGroup) != stats.NextOffset)
            throw new InvalidDataException("SonnetMQ 恢复主题存在未核验的消息，不能启动服务端收件箱。");
    }

    private async Task<bool> PullAndDispatchAsync(
        SonnetMqSubscription subscription, SubscriptionProgress progress, CancellationToken stopPull, CancellationToken cancellationToken)
    {
        IReadOnlyList<SndbMqMessage> messages;
        int limit = subscription.Kind == SonnetMqEventKinds.TelemetryData && _options.TelemetryPullBatchSize > 0
            ? Math.Min(_options.TelemetryPullBatchSize, 1000)
            : Math.Max(1, _options.PullBatchSize);
        bool verifyStored = false;
        if (subscription.Kind == SonnetMqEventKinds.TelemetryData && !progress.ReconciliationConfirmed
            && _options.TelemetryReconcileStartOffset is long start && progress.NextOffset is long next)
        {
            if (next != start)
            {
                progress.Halted = true;
                _logger.LogCritical("主遥测实际位点 {Next} 与已审核对账起点 {Start} 不符，停止订阅。", next, start);
                return true;
            }
            verifyStored = true;
            limit = _options.TelemetryReconcileCount;
        }
        bool retryingConflict = progress.ConflictOffset.HasValue && progress.NextOffset == progress.ConflictOffset;
        using (SonnetMqProcessingMetrics.Measure(subscription.Kind switch
        {
            SonnetMqEventKinds.TelemetryData => SonnetMqProcessingMetrics.TelemetryPull,
            SonnetMqEventKinds.AttributeData => SonnetMqProcessingMetrics.AttributePull,
            _ => null
        }))
        {
            messages = await _client.PullAsync(
                subscription.Topic,
                _options.ConsumerGroup,
                // 重投期间只取冲突消息，不重复解码整批尚未处理的后缀。
                retryingConflict ? 1 : Math.Min(limit, progress.PullLimit),
                stopPull);
        }
        stopPull.ThrowIfCancellationRequested();
        if (progress.NextOffset is long expected)
        {
            progress.DispatchOffset = expected;
            for (int index = 0; index < messages.Count; index++)
            {
                if (expected >= long.MaxValue - index || messages[index].Offset != expected + index)
                {
                    progress.Halted = true;
                    _logger.LogCritical(
                        "SonnetMQ subscription halted for reconciliation. Topic={Topic}, expectedOffset={ExpectedOffset}, returnedOffset={ReturnedOffset}.",
                        subscription.Topic, expected + index, messages[index].Offset);
                    return true;
                }
            }
        }

        // 对账必须整批通过预算检查，不能使用普通消费允许单条超限的例外。
        if (verifyStored && (messages.Count != _options.TelemetryReconcileCount
            || _options.TelemetryBatchMaxBytes > 0 && messages.Sum(static message => (long)message.Payload.Length) > _options.TelemetryBatchMaxBytes))
        {
            progress.Halted = true;
            _logger.LogCritical("主遥测对账区间未能完整拉取或超过字节预算，保留位点 {Offset}。", progress.DispatchOffset);
            return true;
        }
        if (messages.Count == 0)
            return false;

        if (progress.UsesServerInbox && subscription.Kind == SonnetMqEventKinds.TelemetryRecovery)
        {
            // 禁止独立恢复消费者以主主题身份并发写入同一个活动批次。
            progress.Halted = true;
            _logger.LogCritical("SonnetMQ 服务端收件箱检测到恢复消息，保留恢复位点 {Offset} 等待核验。", messages[0].Offset);
            return true;
        }

        var age = subscription.Kind switch
        {
            SonnetMqEventKinds.TelemetryData => SonnetMqProcessingMetrics.TelemetryQueueAge,
            SonnetMqEventKinds.AttributeData => SonnetMqProcessingMetrics.AttributeQueueAge,
            _ => null
        };
        if (age != null)
            _options.QueueMonitor.RecordHead(subscription.Topic, messages[0].Offset, messages[0].TimestampUtc);
        if (age?.Enabled == true)
            age.Record(Math.Max(0, (DateTimeOffset.UtcNow - messages[0].TimestampUtc).TotalMilliseconds));

        if (_options.TelemetryBatchMaxBytes > 0 && !retryingConflict && !verifyStored
            && subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery)
        {
            messages = LimitTelemetryBatch(messages, progress, limit);
        }

        // 对账模式下连解码异常也不能触发常规拒绝或转发。
        progress.DeliveryActive = !verifyStored;
        progress.ActiveMessages = messages;
        progress.DispatchOffset = messages[0].Offset;
        if (progress.DispatchOffset != progress.ConflictOffset)
            progress.ConflictOffset = null;
        if (subscription.Kind is SonnetMqEventKinds.TelemetryData or SonnetMqEventKinds.TelemetryRecovery)
            await DispatchTelemetryBatchAsync(subscription, messages, progress, verifyStored, cancellationToken);
        else
            await DispatchMessagesIndividuallyAsync(subscription, messages, progress, stopPull, cancellationToken);

        return true;
    }

    /// <summary>只解码连续前缀。后缀保留在队列，避免在失败恢复时把未处理消息一并转发。</summary>
    private IReadOnlyList<SndbMqMessage> LimitTelemetryBatch(
        IReadOnlyList<SndbMqMessage> messages, SubscriptionProgress progress, int maxCount)
    {
        long bytes = messages[0].Payload.Length;
        int count = 1;
        for (; count < messages.Count; count++)
        {
            var next = bytes + messages[count].Payload.Length;
            if (next > _options.TelemetryBatchMaxBytes)
                break;
            bytes = next;
        }

        // 只在超限时收缩下次拉取量。积压转为小消息后逐步恢复，避免反复拉取大段未确认后缀。
        if (count < messages.Count || bytes > _options.TelemetryBatchMaxBytes)
        {
            // 超大单条之后已看见小消息时，下一次允许试取两条，解码仍受预算约束。
            bool smallSuffix = count == 1 && messages.Count > 1
                && messages[1].Payload.Length <= _options.TelemetryBatchMaxBytes / 2;
            progress.PullLimit = smallSuffix ? 2 : count;
        }
        else if (count == progress.PullLimit && bytes <= _options.TelemetryBatchMaxBytes / 2)
            progress.PullLimit = (int)Math.Min(maxCount, 2L * count);
        return count == messages.Count ? messages : messages.Take(count).ToArray();
    }

    private async Task DispatchMessagesIndividuallyAsync(
        SonnetMqSubscription subscription,
        IReadOnlyList<SndbMqMessage> messages,
        SubscriptionProgress progress,
        CancellationToken stopPull,
        CancellationToken cancellationToken)
    {
        bool isData = subscription.Kind == SonnetMqEventKinds.AttributeData;
        using var scope = _scopeFactory.CreateScope();
        var subscriber = scope.ServiceProvider.GetRequiredService<ISubscriber>();
        int batchLimit = isData && subscriber is SonnetMqSubscriber ? Math.Clamp(_options.AttributeWriteBatchSize, 1, 16) : 1;
        int fallbackUntil = 0;
        for (int i = 0; i < messages.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var message = messages[i];
            progress.DispatchOffset = message.Offset;
            PlayloadData? attribute = null;
            if (isData)
            {
                try
                {
                    attribute = ReadData(message);
                }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                {
                    await HandleDispatchFailureAsync(subscription, message, progress, ex, cancellationToken);
                    return;
                }
            }

            try
            {
                using var timing = SonnetMqProcessingMetrics.Measure(isData ? SonnetMqProcessingMetrics.AttributeDispatch : null);
                using var recovery = SonnetDbWriteRecovery.Enable(cancellationToken);
                if (attribute != null && _options.DataPartitions > 1)
                    CheckPartition(subscription, message, attribute);
                if (attribute is not null && batchLimit > 1 && i >= fallbackUntil && i + 1 < messages.Count)
                {
                    var batch = ReadAttributePrefix(messages, i, attribute, batchLimit);
                    if (_options.DataPartitions > 1)
                        for (int j = 1; j < batch.Count; j++)
                            CheckPartition(subscription, messages[i + j], batch[j]);
                    if (batch.Count > 1 && await ((SonnetMqSubscriber)subscriber).TryStoreAttributeBatchAsync(batch))
                    {
                        i += batch.Count - 1;
                        progress.Complete(messages[i].Offset);
                        if (stopPull.IsCancellationRequested)
                            return;
                        continue;
                    }
                    // 本段不符合条件时逐条走原链路，不对每个重叠后缀重复预查。
                    fallbackUntil = i + batch.Count;
                }
                if (attribute is not null)
                    await subscriber.StoreAttributeData(attribute);
                else
                    await DispatchAsync(subscriber, subscription.Kind, message);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.None)
            {
                if (isData)
                    throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);

                await HandleDispatchFailureAsync(subscription, message, progress, ex, cancellationToken);
                return;
            }

            progress.Complete(message.Offset);
            // 逐条路径只排空当前消息。
            if (stopPull.IsCancellationRequested)
                return;
        }
    }

    /// <summary>只预解码不同设备的连续属性前缀。错误消息留到原来的位点单独处理。</summary>
    private static List<PlayloadData> ReadAttributePrefix(IReadOnlyList<SndbMqMessage> messages, int start,
        PlayloadData first, int limit)
    {
        var batch = new List<PlayloadData>(limit) { first };
        var devices = new HashSet<Guid> { first.DeviceId };
        long bytes = messages[start].Payload.Length;
        for (int index = start + 1; index < messages.Count && batch.Count < limit; index++)
        {
            bytes += messages[index].Payload.Length;
            if (bytes > 256 * 1024)
                break;
            try
            {
                var next = ReadData(messages[index]);
                if (!devices.Add(next.DeviceId))
                    break;
                batch.Add(next);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                break;
            }
        }
        return batch;
    }

    /// <summary>错路由时保留原位点，禁止同一设备在另一个分区越序写入。</summary>
    private void CheckPartition(SonnetMqSubscription subscription, SndbMqMessage message, PlayloadData data)
    {
        string canonical = subscription.Kind == SonnetMqEventKinds.TelemetryData
            ? SonnetMqEventBusTopics.TelemetryData : SonnetMqEventBusTopics.AttributeData;
        if (message.Topic != subscription.Topic
            || SonnetMqEventBusTopics.Route(canonical, data.DeviceId, _options) != subscription.Topic)
            throw new InvalidDataException("消息设备与消费分区不一致。");
    }

    private async Task DispatchTelemetryBatchAsync(
        SonnetMqSubscription subscription,
        IReadOnlyList<SndbMqMessage> messages,
        SubscriptionProgress progress,
        bool verifyStored,
        CancellationToken cancellationToken)
    {
        using var dispatch = SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryBatchDispatch);
        var payloads = new PlayloadData[messages.Count];
        int decoded = 0;
        Exception? decodeError = null;
        using (SonnetMqProcessingMetrics.Measure(SonnetMqProcessingMetrics.TelemetryBatchDecode))
        {
            try
            {
                for (; decoded < payloads.Length; decoded++)
                {
                    payloads[decoded] = ReadTelemetryData(subscription, messages[decoded]);
                    if (_options.DataPartitions > 1)
                        CheckPartition(subscription, messages[decoded], payloads[decoded]);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                decodeError = ex;
            }
        }

        if (verifyStored)
        {
            // 此区间只许读取，不向存储或规则投递。不能把核验异常送往 NACK 或恢复队列。
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var services = scope.ServiceProvider;
                var pipeline = services.GetRequiredService<EventBusOption>();
                using var recovery = SonnetDbWriteRecovery.Enable(cancellationToken);
                if (decoded != _options.TelemetryReconcileCount)
                    throw new InvalidOperationException("Reconcile check failed: decode.");
                if (services.GetRequiredService<ISubscriber>() is not SonnetMqSubscriber
                    || services.GetService<SonnetDbReceiptWriter>() != null
                    || services.GetRequiredService<IStorage>() is not SonnetDBStorage storage)
                    throw new InvalidOperationException("Reconcile check failed: storage pipeline.");
                if (pipeline.HasNoTelemetryRulesAsync is not { } noRules)
                    throw new InvalidOperationException("Reconcile check failed: rule pipeline.");
                if (!await storage.VerifyStoredBatchAsync(payloads, cancellationToken))
                    throw new InvalidOperationException("Reconcile check failed: stored points.");
                if (!await noRules(payloads))
                    throw new InvalidOperationException("Reconcile check failed: rule cache or bindings.");

                progress.Reconciled = true;
                progress.Complete(messages[^1].Offset);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                progress.Halted = true;
                _logger.LogCritical(ex, "主遥测对账失败，保留原位点 {Offset}。", progress.DispatchOffset);
            }
            return;
        }

        if (decoded != 0)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var recovery = SonnetDbWriteRecovery.Enable(cancellationToken);
                using var scope = _scopeFactory.CreateScope();
                var subscriber = scope.ServiceProvider.GetRequiredService<ISubscriber>();
                using var delivery = progress.UsesServerInbox && subscription.Kind == SonnetMqEventKinds.TelemetryData
                    ? new SonnetDbReceiptWriter.Delivery(scope.ServiceProvider.GetRequiredService<SonnetDbReceiptWriter>(),
                        subscription.Topic, messages[0].Offset, messages[decoded - 1].Offset,
                        _options.CombineNoRulesAck && subscriber is SonnetMqSubscriber && decoded == messages.Count)
                    : null;
                await subscriber.StoreTelemetryDataBatch(new ArraySegment<PlayloadData>(payloads, 0, decoded));
                progress.Completion = delivery?.Completion;
            }
            catch (Exception ex) when (ex.InnerException is SonnetDbReceiptPendingException pending
                && SonnetDbWriteRecovery.IsTelemetryStoragePartial(ex) && pending.Confirmed > 0 && pending.Confirmed < decoded)
            {
                // 只有规则凭证已落盘的连续前缀可以确认。仍未知的点必须留在当前订阅的队首。
                progress.Complete(messages[pending.Confirmed - 1].Offset);
                return;
            }
            catch (TelemetryFieldConflictException ex) when (!cancellationToken.IsCancellationRequested
                && ex.PrefixCompleted && (uint)ex.MessageIndex < (uint)decoded
                && payloads[ex.MessageIndex].DeviceId == ex.DeviceId)
            {
                progress.DeliveryActive = false;
                progress.ConflictOffset = messages[ex.MessageIndex].Offset;
                if (progress.UsesServerInbox)
                {
                    // 主队列保留失败点和后缀。只有已经确认并完成规则的前缀可推进。
                    if (ex.MessageIndex > 0)
                        progress.Complete(messages[ex.MessageIndex - 1].Offset);
                    progress.Halted = true;
                    _logger.LogCritical("SonnetMQ 服务端收件箱字段冲突，停止订阅。Topic={Topic}, offset={Offset}.",
                        subscription.Topic, progress.ConflictOffset);
                    return;
                }
                if (ex.MessageIndex > 0)
                {
                    // 确认失败只重试 ACK。由下一次 Pull 验证冲突位点已成为当前组的队首。
                    progress.Complete(messages[ex.MessageIndex - 1].Offset);
                    return;
                }

                // NACK 若已到达服务端但响应丢失，先核对组位点，不能直接拒绝下一条消息。
                progress.NextOffset = null;
                await RetryFieldConflictAsync(subscription, progress, ex, cancellationToken);
                return;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && SonnetDbWriteRecovery.Classify(ex) == SonnetDbWriteRecovery.Outcome.None)
            {
                throw SonnetDbWriteRecovery.AfterEarlierWrites(ex);
            }
            progress.Complete(messages[decoded - 1].Offset);
        }

        if (decodeError is not null)
        {
            progress.DispatchOffset = messages[decoded].Offset;
            await HandleDispatchFailureAsync(subscription, messages[decoded], progress, decodeError, cancellationToken);
        }
    }

    private async Task HandleDispatchFailureAsync(
        SonnetMqSubscription subscription,
        SndbMqMessage message,
        SubscriptionProgress progress,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (progress.UsesServerInbox)
        {
            progress.DeliveryActive = false;
            progress.Halted = true;
            _logger.LogCritical("SonnetMQ 服务端收件箱消息校验失败，保留原位点。Topic={Topic}, offset={Offset}, error={Error}.",
                subscription.Topic, message.Offset, exception.GetType().Name);
            return;
        }
        int maxAttempts = Math.Max(1, _options.MaxDeliveryAttempts);
        if (progress.FailedOffset != message.Offset)
        {
            progress.FailedOffset = message.Offset;
            progress.FailedAttempts = 0;
        }
        if (progress.FailedAttempts < maxAttempts)
            progress.FailedAttempts++;
        int attempts = progress.FailedAttempts;

        progress.DeliveryActive = false;
        if (attempts < maxAttempts)
        {
            _logger.LogWarning(
                exception,
                "SonnetMQ event dispatch failed. It will be retried. topic={Topic}, offset={Offset}, attempt={Attempt}, maxAttempts={MaxAttempts}",
                message.Topic,
                message.Offset,
                attempts,
                maxAttempts);
            return;
        }

        await PublishDeadLetterAsync(subscription, message, exception, attempts, cancellationToken);
        progress.LastMessageInvalid = true;
        progress.Complete(message.Offset);
        _logger.LogError(
            exception,
            "SonnetMQ event dispatch failed permanently and was moved to dead letter. topic={Topic}, offset={Offset}, attempts={Attempts}",
            message.Topic,
            message.Offset,
            attempts);
    }

    private async Task PublishDeadLetterAsync(
        SonnetMqSubscription subscription,
        SndbMqMessage message,
        Exception exception,
        int attempts,
        CancellationToken cancellationToken)
    {
        string deadLetterTopic = subscription.Topic + _options.DeadLetterTopicSuffix;
        var deadLetter = new SonnetMqDeadLetterMessage(
            subscription.Topic,
            message.Offset,
            subscription.Kind,
            message.TimestampUtc,
            DateTimeOffset.UtcNow,
            attempts,
            message.Headers,
            exception.GetType().FullName ?? exception.GetType().Name,
            exception.Message,
            Truncate(exception.ToString(), Math.Max(256, _options.DeadLetterStackTraceMaxChars)),
            Convert.ToBase64String(message.Payload));

        byte[] payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(deadLetter));
        await _client.PublishAsync(deadLetterTopic, payload, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["content-type"] = "application/json",
            ["x-sonnetmq-dead-letter"] = "true"
        }, cancellationToken);
    }

    private async Task ParkTelemetryForRecoveryAsync(
        SubscriptionProgress progress,
        IReadOnlyList<SndbMqMessage> messages,
        CancellationToken cancellationToken)
    {
        foreach (var message in messages)
        {
            var headers = new Dictionary<string, string>(message.Headers, StringComparer.Ordinal)
            {
                ["x-sonnetmq-recovery"] = "true",
                ["x-original-topic"] = message.Topic,
                ["x-original-offset"] = message.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            try
            {
                await _client.PublishAsync(
                    SonnetMqEventBusTopics.TelemetryRecovery,
                    message.Payload,
                    headers,
                    cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // 部分转发可能已被恢复消费者执行，不能自动从批首重发。
                progress.Halted = true;
                progress.DeliveryActive = false;
                _logger.LogCritical(ex,
                    "SonnetMQ recovery publish unconfirmed. Subscription halted. Topic={Topic}, batchStart={Start}, unconfirmed={Offset}.",
                    message.Topic, messages[0].Offset, message.Offset);
                return;
            }
        }

        progress.DeliveryActive = false;
        progress.ParkedForRecovery = true;
        progress.Complete(messages[^1].Offset);
    }

    /// <summary>兼容旧模式的明确字段冲突。只能拒绝当前队首，禁止在此路径附带确认前缀。</summary>
    private async Task RetryFieldConflictAsync(
        SonnetMqSubscription subscription,
        SubscriptionProgress progress,
        TelemetryFieldConflictException exception,
        CancellationToken cancellationToken)
    {
        var result = await _client.NackAsync(
            subscription.Topic,
            _options.ConsumerGroup,
            progress.DispatchOffset,
            Truncate(exception.Message, 1024),
            cancellationToken);
        progress.NextOffset = result.NextOffset;
        progress.DeliveryActive = false;
        if (result.NextOffset != progress.DispatchOffset + (result.DeadLettered ? 1 : 0))
        {
            progress.Halted = true;
            _logger.LogCritical("SonnetMQ unexpected NACK result. Topic={Topic}, rejected={Rejected}, next={Next}.",
                subscription.Topic, progress.DispatchOffset, result.NextOffset);
            return;
        }
        SonnetMqProcessingMetrics.RecordDelivery(subscription.Kind, result.DeadLettered ? "dead_lettered" : "retry", 1);
        if (result.DeadLettered)
            SonnetMqProcessingMetrics.RecordFieldRejection(subscription.Kind, exception.Reason);
        progress.ActiveMessages = null;
        _logger.LogWarning(
            exception,
            "SonnetMQ event processing failed. The queue will redeliver or dead-letter it. topic={Topic}, offset={Offset}, deliveryAttempt={DeliveryAttempt}, deadLettered={DeadLettered}.",
            subscription.Topic,
            progress.DispatchOffset,
            result.DeliveryAttempt,
            result.DeadLettered);
        // 队列已经持久化死信并返回下一位点，后续正常设备无需等待本条消息的重试间隔。
        if (!result.DeadLettered)
            await Task.Delay(25, cancellationToken);
    }

    /// <summary>确认已完成的位点并记录遥测或属性的确认耗时。</summary>
    private async Task<long> AckAsync(SonnetMqSubscription subscription, SubscriptionProgress progress,
        long offset, CancellationToken cancellationToken)
    {
        if (progress.ActiveMessages is not { Count: > 0 } batch || progress.NextOffset != batch[0].Offset
            || offset < batch[0].Offset || offset > batch[^1].Offset)
            throw new InvalidDataException("待确认位点不属于当前连续批次。");
        using var timing = SonnetMqProcessingMetrics.Measure(subscription.Kind switch
        {
            SonnetMqEventKinds.TelemetryData => SonnetMqProcessingMetrics.TelemetryAck,
            SonnetMqEventKinds.AttributeData => SonnetMqProcessingMetrics.AttributeAck,
            _ => null
        });
        try
        {
            return await _client.AckAsync(subscription.Topic, _options.ConsumerGroup, offset, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "SonnetMQ ACK 结果未知，先核验消费组。Topic={Topic}, offset={Offset}.",
                subscription.Topic, offset);
            return await ResolveAckAsync(subscription.Topic, batch[0].Offset, offset, progress.GroupObserved, cancellationToken);
        }
    }

    /// <summary>ACK 丢包后最多查询五次。只在位点仍为批首时再发原确认，其他变化一律停止。</summary>
    private async Task<long> ResolveAckAsync(string topic, long first, long last, bool groupObserved, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        const int maxReads = 5;
        for (int attempt = 0; attempt < maxReads; attempt++)
        {
            var stop = deadline.Token;
            await Task.Delay(250 << attempt, stop);
            SndbMqStats stats;
            try
            {
                stats = await _client.GetStatsAsync(topic, stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested && attempt + 1 < maxReads)
            {
                _logger.LogWarning(ex, "SonnetMQ ACK 位点核验暂时失败。Topic={Topic}, attempt={Attempt}.", topic, attempt + 1);
                continue;
            }

            bool registered = stats.ConsumerOffsets.TryGetValue(_options.ConsumerGroup, out long next);
            long earliest = stats.NextOffset - stats.MessageCount;
            if (earliest < 0 || stats.NextOffset <= last || !registered && groupObserved
                || registered && (next < earliest || next > stats.NextOffset))
                throw new InvalidDataException("SonnetMQ 消费组消失或已确认批次超出队列范围。");
            if (registered && next == last + 1)
                return next;
            if (first < earliest || (registered ? next : earliest) != first)
                throw new InvalidDataException("SonnetMQ 消费位点已改变，不能重新发送 ACK。");
            if (attempt + 1 == maxReads)
                break;
            groupObserved |= registered;
            try
            {
                return await _client.AckAsync(topic, _options.ConsumerGroup, last, stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "SonnetMQ 重发原 ACK 结果未知。Topic={Topic}, attempt={Attempt}.", topic, attempt + 1);
            }
        }
        throw new InvalidDataException("SonnetMQ ACK 核验次数已用尽，消费组位点未推进。");
    }

    private sealed class SubscriptionProgress
    {
        public bool UsesServerInbox { get; init; }
        public bool GroupObserved { get; set; }
        public int PullLimit { get; set; } = int.MaxValue;
        public long? PendingAck { get; set; }
        public Func<CancellationToken, Task>? Completion { get; set; }
        public long? NextOffset { get; set; }
        public long DispatchOffset { get; set; }
        public long? ConflictOffset { get; set; }
        public long? ReceiptOffset { get; set; }
        public int ReceiptRetries { get; set; }
        public long ReceiptStarted { get; set; }
        public long? FailedOffset { get; set; }
        public int FailedAttempts { get; set; }
        public IReadOnlyList<SndbMqMessage>? ActiveMessages { get; set; }
        public bool DeliveryActive { get; set; }
        public bool Halted { get; set; }
        public bool LastMessageInvalid { get; set; }
        public bool ParkedForRecovery { get; set; }
        public bool Reconciled { get; set; }
        public bool ReconciliationConfirmed { get; private set; }

        /// <summary>ACK 读回成功后仅计一次。末条转入错误队列时，前面完成的消息单独计数。</summary>
        public void RecordAcknowledged(string kind, long offset)
        {
            if (ActiveMessages is { Count: > 0 } messages)
            {
                long confirmed = offset - messages[0].Offset + 1;
                if (LastMessageInvalid)
                {
                    SonnetMqProcessingMetrics.RecordDelivery(kind, "invalid", 1);
                    confirmed--;
                }
                SonnetMqProcessingMetrics.RecordDelivery(kind, Reconciled ? "reconciled" : ParkedForRecovery ? "parked" : "completed", confirmed);
            }
            ReconciliationConfirmed |= Reconciled;
            Reconciled = false;
            LastMessageInvalid = false;
            ParkedForRecovery = false;
        }

        public void Complete(long offset)
        {
            PendingAck = offset;
            if (FailedOffset <= offset)
                FailedOffset = null;
        }
    }

    private static Task DispatchAsync(ISubscriber subscriber, string kind, SndbMqMessage message)
        => kind switch
        {
            SonnetMqEventKinds.Alarm => subscriber.OccurredAlarm(ReadJson<CreateAlarmDto>(message)),
            SonnetMqEventKinds.CreateDevice => subscriber.CreateDevice(ReadJson<Guid>(message)),
            SonnetMqEventKinds.DeleteDevice => subscriber.DeleteDevice(ReadJson<Guid>(message)),
            SonnetMqEventKinds.Connect => DispatchConnectAsync(subscriber, message),
            SonnetMqEventKinds.Active => DispatchActiveAsync(subscriber, message),
            _ => Task.CompletedTask
        };

    private static Task DispatchConnectAsync(ISubscriber subscriber, SndbMqMessage message)
    {
        var status = ReadJson<DeviceConnectStatus>(message);
        return subscriber.Connect(status.DeviceId, status.ConnectStatus);
    }

    private static Task DispatchActiveAsync(ISubscriber subscriber, SndbMqMessage message)
    {
        var status = ReadJson<DeviceActivityStatus>(message);
        return subscriber.Active(status.DeviceId, status.Activity, status.EventTimeUtc);
    }

    private static T ReadJson<T>(SndbMqMessage message)
    {
        return JsonSerializer.Deserialize<T>(message.Payload, JsonOptions.Default)
            ?? throw new InvalidDataException($"SonnetMQ payload cannot be deserialized as {typeof(T).Name}.");
    }

    private static PlayloadData ReadData(SndbMqMessage message)
    {
        var data = ReadJson<PlayloadData>(message);
        return data.MsgBody is not null ? data : throw new InvalidDataException("SonnetMQ data payload has no message body.");
    }

    /// <summary>主主题只信任当前位点。恢复主题必须能还原原始身份，避免用恢复位点写出第二份数据。</summary>
    internal static PlayloadData ReadTelemetryData(SonnetMqSubscription subscription, SndbMqMessage message)
    {
        var data = ReadData(message);
        var sourceOffset = message.Offset;
        bool isRecovery = subscription.Kind == SonnetMqEventKinds.TelemetryRecovery;
        if (isRecovery && (!message.Headers.TryGetValue("x-original-topic", out var originalTopic)
            || !string.Equals(originalTopic, SonnetMqEventBusTopics.TelemetryData, StringComparison.Ordinal)
            || !message.Headers.TryGetValue("x-original-offset", out var originalOffsetText)
            || !long.TryParse(originalOffsetText, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out sourceOffset)))
        {
            throw new InvalidDataException("SonnetMQ telemetry recovery requires the original telemetry topic and offset.");
        }

        data.IngestionKey = BuildTelemetryIngestionKey(isRecovery ? SonnetMqEventBusTopics.TelemetryData : subscription.Topic, sourceOffset);
        data.IsRecoveryReplay = isRecovery || (message.Headers.TryGetValue("x-delivery-attempt", out var attempt)
            && int.TryParse(attempt, out var deliveryAttempt)
            && deliveryAttempt > 0);
        return data;
    }

    private static string BuildTelemetryIngestionKey(string topic, long offset)
        => TelemetryIngestionKeyPrefix
           + topic
           + ":"
           + offset.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
            return value;

        return value[..maxLength];
    }

    private sealed record SonnetMqDeadLetterMessage(
        string SourceTopic,
        long SourceOffset,
        string Kind,
        DateTimeOffset SourceTimestampUtc,
        DateTimeOffset FailedAtUtc,
        int Attempts,
        IReadOnlyDictionary<string, string> Headers,
        string ErrorType,
        string ErrorMessage,
        string StackTrace,
        string PayloadBase64);

}
