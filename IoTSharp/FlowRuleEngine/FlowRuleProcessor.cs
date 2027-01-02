using Castle.Components.DictionaryAdapter;
using EasyCaching.Core;
using IoTSharp.Data;
using IoTSharp.Interpreter;
using IoTSharp.TaskActions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Extensions;
using IoTSharp.Contracts;
using IoTSharp.Data.Extensions;
using IoTSharp.Storage;
using IoTSharp.EventBus;
using SonnetDB.Caching.EasyCaching;
using SonnetDB.Data.Kv;

namespace IoTSharp.FlowRuleEngine
{
    public class FlowRuleProcessor
    {
        private sealed record CachedFlowRule(FlowRule Rule, List<Flow> Flows, Guid TenantId, Guid CustomerId);
        private sealed record RuleKeys(Guid DeviceId, bool Attribute, string First, string Second);
        private const int RuleKeySlots = 2048;
        private RuleKeys[] _ruleKeyNames;
        private static readonly TimeSpan RuleLookupLimit = TimeSpan.FromSeconds(30);

        private readonly IServiceScopeFactory _scopeFactor;
        private readonly ILogger<FlowRuleProcessor> _logger;
        private readonly AppSettings _setting;
        private readonly IEasyCachingProvider _caching;
        private readonly TaskExecutorHelper _helper;
        private readonly int _maximumiteration = 1000;


        public FlowRuleProcessor(ILogger<FlowRuleProcessor> logger, IServiceScopeFactory scopeFactor, IOptions<AppSettings> options, TaskExecutorHelper helper, IEasyCachingProviderFactory factory)
        {
            string _hc_Caching = $"{nameof(CachingUseIn)}-{Enum.GetName(options.Value.CachingUseIn)}";
            _scopeFactor = scopeFactor;
            _logger = logger;
            _setting = options.Value;
            _caching = factory.GetCachingProvider(_hc_Caching);
            _helper = helper;
        }

        /// <summary>按设备和事件查找规则。有序消费只重试规则启动前的只读查询。</summary>
        public async Task RunRules(Guid devid, object obj, EventType mountType)
        {
            bool ordered = SonnetDbWriteRecovery.IsEnabled && mountType is EventType.Telemetry or EventType.TelemetryArray or EventType.Attribute;
            try
            {
                async Task<Guid[]> LoadRuleIdsAsync()
                {
                    using var scope = _scopeFactor.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    if (ordered && _setting.ParallelRulePrecheck && _caching is SonnetDbEasyCachingProvider)
                        return await context.DeviceRules
                            .Where(binding => binding.Device.Id == devid && binding.FlowRule.MountType == mountType)
                            .Select(binding => binding.FlowRule.RuleId).ToArrayAsync(SonnetDbWriteRecovery.DispatchToken);
                    return await context.GerDeviceRulesIdList(devid, mountType);
                }

                CacheValue<Guid[]> rules;
                if (ordered && _setting.ParallelRulePrecheck && _caching is SonnetDbEasyCachingProvider)
                {
                    // 旧的 ID 列表可能仍有命中但缺少新绑定。命中只让消息进入分发，执行前重查绑定。
                    var ids = await ReadRuleLookupAsync(LoadRuleIdsAsync, SonnetDbWriteRecovery.DispatchToken);
                    rules = new CacheValue<Guid[]>(ids, ids.Length != 0);
                }
                else
                {
                    var cacheKey = $"ruleid_{devid}_{Enum.GetName(mountType)}";
                    var expiration = TimeSpan.FromSeconds(_setting.RuleCachingExpiration);
                    if (_caching is SonnetDbEasyCachingProvider)
                    {
                        rules = ordered
                            ? await ReadRuleLookupAsync(() => _caching.GetAsync<Guid[]>(cacheKey), SonnetDbWriteRecovery.DispatchToken)
                            : await _caching.GetAsync<Guid[]>(cacheKey);
                        // 未找到绑定时不写负缓存，允许下一批读取新增规则。
                        if (!rules.HasValue)
                        {
                            var ruleIds = ordered
                                ? await ReadRuleLookupAsync(LoadRuleIdsAsync, SonnetDbWriteRecovery.DispatchToken)
                                : await LoadRuleIdsAsync();
                            if (ruleIds != null)
                            {
                                await _caching.SetAsync(cacheKey, ruleIds, expiration);
                                rules = new CacheValue<Guid[]>(ruleIds, true);
                            }
                        }
                    }
                    else
                    {
                        rules = await _caching.GetAsync(cacheKey, LoadRuleIdsAsync, expiration);
                    }
                }
                if (rules.HasValue && rules.Value != null)
                {
                    if (ordered)
                    {
                        foreach (var ruleId in rules.Value)
                        {
                            var operations = await RunFlowRules(ruleId, obj, devid, FlowRuleRunType.Normal, null);
                            if (operations?.Any(operation => operation.NodeStatus is 2 or 3) == true)
                                throw new InvalidOperationException($"设备 {devid} 的规则链 {ruleId} 未执行成功。");
                        }
                    }
                    else
                    {
                        foreach (var ruleId in rules.Value)
                            _ = RunRuleInBackgroundAsync(ruleId, obj, devid);
                    }
                }
                else
                {
                    _logger.LogDebug("设备 {DeviceId} 未找到相关规则链", devid);
                }
            }
            catch (Exception ex) when (!ordered)
            {
                _logger.LogError(ex, "设备 {DeviceId} 处理规则链异常，异常类型 {ExceptionType}", devid, ex.GetType().Name);

            }
        }

        /// <summary>回执路径以当前数据库绑定为准。执行前仅重试读取，已经开始的动作不能自动重放。</summary>
        internal async Task RunReceiptRulesAsync(TelemetryRuleSource source, object data, EventType kind)
        {
            var stop = SonnetDbWriteRecovery.DispatchToken;
            var ruleIds = await ReadRuleLookupAsync(async () =>
            {
                using var scope = _scopeFactor.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                return await context.DeviceRules
                    .Where(binding => binding.Device.Id == source.DeviceId && binding.FlowRule.MountType == kind)
                    .Select(binding => binding.FlowRule.RuleId).Distinct().ToArrayAsync(stop);
            }, stop);
            foreach (var ruleId in ruleIds)
            {
                var operations = await RunFlowRulesCoreAsync(ruleId, data, source.DeviceId, FlowRuleRunType.Normal,
                    source.BusinessId(ruleId, kind), source, kind);
                if (operations is not { Count: > 0 } || operations.Any(operation => operation.NodeStatus != 1))
                    throw new InvalidOperationException($"设备 {source.DeviceId} 的规则链 {ruleId} 未执行成功。");
            }
        }

        private async Task RunRuleInBackgroundAsync(Guid ruleId, object data, Guid deviceId)
        {
            try
            {
                await RunFlowRules(ruleId, data, deviceId, FlowRuleRunType.Normal, null);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "为设备{DeviceId}执行规则链{RuleId}时遇到错误", deviceId, ruleId);
            }
        }

        /// <summary>
        /// 在原调用栈内退避，只重复当前只读查询。先前设备及当前设备已完成的规则不会重放。
        /// 30 秒后不再发起新读取，已经发出的请求仍由提供程序控制超时。
        /// </summary>
        internal static async Task<T> ReadRuleLookupAsync<T>(Func<Task<T>> read, CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            const int maxAttempts = 12;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await read();
                }
                catch (Exception ex) when (attempt + 1 < maxAttempts && (SonnetDbWriteRecovery.IsTransientDatabaseError(ex)
                    || SonnetDbWriteRecovery.WasRejected(ex)))
                {
                    var delay = TimeSpan.FromMilliseconds(Math.Min(4000, 50 << attempt));
                    if (Stopwatch.GetElapsedTime(started) + delay >= RuleLookupLimit)
                        throw;
                    SonnetMqProcessingMetrics.RecordRuleLookupRetry();
                    await Task.Delay(delay, cancellationToken);
                    if (Stopwatch.GetElapsedTime(started) >= RuleLookupLimit)
                        throw;
                }
            }
            throw new InvalidOperationException("规则读取未返回结果。");
        }

        /// <summary>对账只接受整批明确无规则的结论，超时、缓存命中或任一设备有绑定均拒绝跳过。</summary>
        /// <param name="messages">已经写入的当前遥测批次。</param>
        /// <returns>双方均确认无规则时返回 true，结果仅供当前批次使用。</returns>
        public async Task<bool> HasNoTelemetryRulesAsync(IReadOnlyCollection<PlayloadData> messages)
            => messages.Count > 0 && (await LookupTelemetryRulesAsync(messages, retryTimeout: false)).Messages.Count == 0;

        /// <summary>普通分发只保留缓存或数据库命中的设备。逐点回执在数据库持续拒绝读取时保留原位点。</summary>
        /// <param name="messages">已经持久化的有序消息或连续前缀。</param>
        /// <param name="pointReceipts">本次订阅是否采用逐点回执和持久化规则凭证。</param>
        /// <returns>待分发的原始消息以及固定诊断原因。</returns>
        internal Task<(IReadOnlyCollection<PlayloadData> Messages, string Reason)> SelectTelemetryRuleMessagesAsync(
            IReadOnlyCollection<PlayloadData> messages, bool pointReceipts = false)
            => LookupTelemetryRulesAsync(messages, retryTimeout: true, pointReceipts: pointReceipts);

        /// <summary>只读退避耗尽后，逐点回执须在取得规则执行权之前报告数据库拒绝。普通超时仍允许逐条核验。</summary>
        internal static bool ShouldStopReceiptPrecheck(bool pointReceipts, Exception error)
            => pointReceipts && (SonnetDbWriteRecovery.IsTransientDatabaseError(error)
                || SonnetDbWriteRecovery.WasRejected(error));

        /// <summary>只重试规则执行前的预查。普通分发可在首次超时后复查一次，避免短暂抖动引发整批逐条读取。</summary>
        private async Task<(IReadOnlyCollection<PlayloadData> Messages, string Reason)> LookupTelemetryRulesAsync(
            IReadOnlyCollection<PlayloadData> messages, bool retryTimeout, bool pointReceipts = false)
        {
            var stop = SonnetDbWriteRecovery.DispatchToken;
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await ReadRuleLookupAsync(async () =>
                {
                    var result = await CheckBatchAsync(messages, stop);
                    if (!retryTimeout || result.Reason != "timeout" || Stopwatch.GetElapsedTime(started) >= RuleLookupLimit)
                        return result;
                    retryTimeout = false;
                    await Task.Delay(50, stop);
                    if (Stopwatch.GetElapsedTime(started) >= RuleLookupLimit)
                        return result;
                    SonnetMqProcessingMetrics.RecordRulePrecheck("retry", "timeout", messages.Count);
                    return await CheckBatchAsync(messages, stop);
                }, stop);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested && !ShouldStopReceiptPrecheck(pointReceipts, ex))
            {
                _logger.LogDebug(ex, "遥测批次规则检查未完成，恢复逐条查询。");
                return (messages, "lookup_error");
            }
        }

        /// <summary>仅为当前属性小批核验缓存及设备绑定。不复用遥测的无规则结论，未知时逐条处理。</summary>
        internal async Task<bool> HasNoAttributeRulesAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            var stop = SonnetDbWriteRecovery.DispatchToken;
            try
            {
                return messages.Count is >= 2 and <= 16
                    && (await CheckBatchAsync(messages, stop, attributes: true)).Messages.Count == 0;
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "属性规则核验未完成，恢复逐条处理。");
                return false;
            }
        }

        /// <summary>固定容量仅复用键名。槽位冲突或不同来源时替换，不缓存任何绑定或设备归属结论。</summary>
        private RuleKeys NamesFor(Guid device, bool attributes)
        {
            var names = LazyInitializer.EnsureInitialized(ref _ruleKeyNames, static () => new RuleKeys[RuleKeySlots]);
            int slot = (device.GetHashCode() ^ (attributes ? 1 : 0)) & (RuleKeySlots - 1);
            var hit = Volatile.Read(ref names[slot]);
            if (hit != null && hit.DeviceId == device && hit.Attribute == attributes)
                return hit;
            var result = attributes
                ? new RuleKeys(device, true, $"ruleid_{device}_{nameof(EventType.Attribute)}", string.Empty)
                : new RuleKeys(device, false, $"ruleid_{device}_{nameof(EventType.Telemetry)}",
                    $"ruleid_{device}_{nameof(EventType.TelemetryArray)}");
            Volatile.Write(ref names[slot], result);
            return result;
        }

        /// <summary>
        /// 只并行两个相互独立的只读入口。EF 查询始终在单一上下文上按顺序执行。
        /// 无绑定版本水位时，提前结束的空查询必须在缓存完成后重查。任一分支失败仍等另一分支退出。
        /// </summary>
        internal static async Task<(bool Complete, bool HasBindings)> ReadParallelRuleSourcesAsync(
            Func<CancellationToken, Task<bool>> cache, Func<CancellationToken, Task<bool>> anyBindings,
            CancellationToken stop, CancellationToken deadline)
        {
            deadline.ThrowIfCancellationRequested();
            // 用异步包装接住调用端同步抛出的异常，避免留下无人观察的另一条读操作。
            async Task<bool> ReadCache() => await cache(deadline);
            var cached = ReadCache();
            async Task<bool> ReadBindings()
            {
                bool any = await anyBindings(deadline);
                if (!any && !cached.IsCompleted)
                {
                    if (!await cached)
                        return false;
                    deadline.ThrowIfCancellationRequested();
                    any = await anyBindings(deadline);
                }
                return any;
            }

            var bindings = ReadBindings();
            var both = Task.WhenAll(cached, bindings);
            try
            {
                await both;
            }
            catch
            {
                stop.ThrowIfCancellationRequested();
                // 两侧同时失败时，保留准入拒绝供上层只读退避及逐点回执保护判断。
                var rejection = both.Exception?.InnerExceptions.FirstOrDefault(error => ShouldStopReceiptPrecheck(true, error));
                if (rejection != null)
                    ExceptionDispatchInfo.Throw(rejection);
                throw;
            }
            deadline.ThrowIfCancellationRequested();
            return (await cached, await bindings);
        }

        /// <summary>一轮共用一秒期限。属性只看属性事件，遥测任一事件命中都保留该设备的两类调用。</summary>
        private async Task<(IReadOnlyCollection<PlayloadData> Messages, string Reason)> CheckBatchAsync(
            IReadOnlyCollection<PlayloadData> messages, CancellationToken stop, bool attributes = false)
        {
            if (_caching is not SonnetDbEasyCachingProvider { Database: SndbKvClient cache }
                || messages.Count is 0 or > 16384)
            {
                return (messages, "unsupported");
            }

            var started = Stopwatch.GetTimestamp();
            var timeLimit = TimeSpan.FromSeconds(1);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(timeLimit);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                var devices = messages.Select(message => message.DeviceId).Distinct().ToArray();
                if (devices.Length == 0 || devices.Contains(Guid.Empty))
                    return (messages, "invalid_device");

                // 单次读取最多 1024 个键。所有分块共用一个检查时限，不跨批保留无绑定结论。
                var matched = new HashSet<Guid>();
                const int devicesPerRead = 512;
                Guid[][] groups = devices.Length <= devicesPerRead ? [devices]
                    : System.Linq.Enumerable.Chunk(devices, devicesPerRead).ToArray();
                async Task<bool> ReadCacheAsync(CancellationToken token)
                {
                    foreach (var group in groups)
                    {
                        token.ThrowIfCancellationRequested();
                        int stride = attributes ? 1 : 2;
                        var keys = new string[group.Length * stride];
                        for (int i = 0; i < group.Length; i++)
                        {
                            if (_setting.ParallelRulePrecheck)
                            {
                                var names = NamesFor(group[i], attributes);
                                keys[stride * i] = names.First;
                                if (!attributes)
                                    keys[stride * i + 1] = names.Second;
                            }
                            else if (attributes)
                                keys[i] = $"ruleid_{group[i]}_{nameof(EventType.Attribute)}";
                            else
                            {
                                keys[2 * i] = $"ruleid_{group[i]}_{nameof(EventType.Telemetry)}";
                                keys[2 * i + 1] = $"ruleid_{group[i]}_{nameof(EventType.TelemetryArray)}";
                            }
                        }
                        var cachedRules = await cache.GetManyAsync(
                            _setting.CachingUseSonnetDBKeyspace, _setting.CachingUseSonnetDBNamespace, keys, token);
                        if (cachedRules.Count != keys.Length)
                            return false;
                        for (int i = 0; i < keys.Length; i++)
                        {
                            if (!cachedRules.TryGetValue(keys[i], out var value))
                                return false;
                            if (value != null)
                                matched.Add(group[i / stride]);
                        }
                    }
                    return true;
                }

                if (!_setting.ParallelRulePrecheck && !await ReadCacheAsync(deadline.Token))
                    return (messages, "incomplete_cache");
                deadline.Token.ThrowIfCancellationRequested();
                using var scope = _scopeFactor.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                bool any;
                if (_setting.ParallelRulePrecheck)
                {
                    var sources = await ReadParallelRuleSourcesAsync(ReadCacheAsync,
                        token => context.DeviceRules.AnyAsync(token), stop, deadline.Token);
                    if (!sources.Complete)
                        return (messages, "incomplete_cache");
                    any = sources.HasBindings;
                }
                else
                    any = await context.DeviceRules.AnyAsync(deadline.Token);
                bool cacheHit = matched.Count > 0, bindingHit = false;
                // 命中任意绑定后仍须按本批设备和本次事件类型读取，不能从缓存推断实时绑定。
                if (any)
                {
                    foreach (var group in groups)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var candidates = context.DeviceRules.Where(rule => group.Contains(rule.Device.Id));
                        var applicable = attributes
                            ? candidates.Where(rule => rule.FlowRule.MountType == EventType.Attribute)
                            : candidates.Where(rule => rule.FlowRule.MountType == EventType.Telemetry || rule.FlowRule.MountType == EventType.TelemetryArray);
                        var bound = await applicable
                            .Select(rule => rule.Device.Id).Distinct().ToArrayAsync(deadline.Token);
                        if (bound.Length > 0 && bound.Except(group).Any())
                            return (messages, "invalid_binding");
                        bindingHit |= bound.Length > 0;
                        matched.UnionWith(bound);
                    }
                }
                IReadOnlyCollection<PlayloadData> selected = matched.Count == 0 ? Array.Empty<PlayloadData>()
                    : matched.Count == devices.Length ? messages
                    : messages.Where(message => matched.Contains(message.DeviceId)).ToArray();
                stop.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= timeLimit)
                    return (messages, "timeout");
                var reason = (cacheHit, bindingHit) switch
                {
                    (true, true) => "cache_and_binding",
                    (true, false) => "cache",
                    (false, true) => "binding",
                    _ => "empty"
                };
                return (selected, reason);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                return (messages, "timeout");
            }
        }

        /// <summary>
        ///运行指定规则链的规则
        /// </summary>
        /// <param name="ruleid"> 规则Id</param>
        /// <param name="data">数据</param>
        /// <param name="deviceId">创建者(可以是模拟器(测试)，可以是设备，在EventType中区分一下)</param>
        /// <param name="type">类型</param>
        /// <param name="bizId">业务Id(第三方唯一Id，用于取回事件以及记录的标识)</param>
        /// <returns> 返回所有节点的记录信息，需要保存则保存</returns>

        public Task<List<FlowOperation>> RunFlowRules(Guid ruleid, object data, Guid deviceId, FlowRuleRunType type, string bizId)
            => RunFlowRulesCoreAsync(ruleid, data, deviceId, type, bizId, null, EventType.None);

        /// <summary>检查计算所使用的真实节点，不能依赖图编辑器的校验。</summary>
        internal bool CanExecuteNode(Flow node) => RuleScriptPolicy.CanExecute(_setting, node);

        /// <summary>回执规则在动作前落下业务标识与版本证据，其他入口沿用原有缓存和业务标识。</summary>
        private async Task<List<FlowOperation>> RunFlowRulesCoreAsync(Guid ruleid, object data, Guid deviceId,
            FlowRuleRunType type, string bizId, TelemetryRuleSource source, EventType kind)
        {
            var _allflowoperation = new List<FlowOperation>();
            var cacheRule = source == null && type != FlowRuleRunType.TestPurpose ? await GetFlowRule(ruleid)
                : new CacheValue<CachedFlowRule>(await LoadFlowRuleAsync(ruleid), true);
            if (cacheRule is { HasValue: true, Value.Rule: not null })
            {
                FlowRule rule = cacheRule.Value.Rule;
                var _allFlows = cacheRule.Value.Flows;
                if (type == FlowRuleRunType.TestPurpose && _allFlows.Any(node => !CanExecuteNode(node)))
                    throw new UnauthorizedAccessException(RuleScriptPolicy.Denied);
                _logger.LogInformation("开始执行规则链 {RuleId}", ruleid);
                var @event = new BaseEvent()
                {
                    CreaterDateTime = DateTime.UtcNow,
                    Creator = deviceId,
                    EventDesc = $"Event Rule:{rule?.Name}({ruleid}) device is {deviceId}",
                    EventName = $"开始执行规则链{rule?.Name}({ruleid})",
                    MataData = JsonObjectSerializer.Serialize(data),
                    FlowRule = rule,
                    Bizid = bizId,
                    Type = type,
                    EventStaus = 1
                };
                using (var sp = _scopeFactor.CreateScope())
                {
                    using (var context = sp.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                    {
                        // 命中旧缓存时也要核对当前归属，不能把旧图的动作记到新客户名下。
                        var tenantId = cacheRule.Value.TenantId;
                        var customerId = cacheRule.Value.CustomerId;
                        var definitions = RulesWithActiveOwnership(context)
                            .Where(c => c.RuleId == ruleid && c.Tenant.Id == tenantId && c.Customer.Id == customerId)
                            .Include(c => c.Customer).Include(c => c.Tenant);
                        var r = await definitions.FirstOrDefaultAsync(source == null ? default : SonnetDbWriteRecovery.DispatchToken);
                        if (r == null)
                        {
                            if (source != null || SonnetDbWriteRecovery.IsEnabled)
                                throw new InvalidOperationException($"规则链 {ruleid} 的归属已失效或发生变化。");
                            return null;
                        }
                        if (source != null)
                        {
                            if (r.Tenant.Id != source.TenantId || r.MountType != kind || rule.MountType != kind
                                || r.Version != rule.Version || r.SubVersion != rule.SubVersion)
                                throw new InvalidOperationException($"遥测规则 {ruleid} 的租户、挂载事件或版本与执行身份不一致。");
                            @event.BizData = JsonObjectSerializer.Serialize(new
                            {
                                Schema = "iotsharp.telemetry.rule.v1", source.IngestionKey, source.TenantId,
                                source.DeviceId, EventType = kind, rule.RuleId, rule.Version, rule.SubVersion
                            });
                        }
                        @event.FlowRule = r;
                        @event.Tenant = r.Tenant;
                        @event.Customer = r.Customer;
                        context.BaseEvents.Add(@event);
                        var saved = source == null ? context.SaveChanges()
                            : await context.SaveChangesAsync(SonnetDbWriteRecovery.DispatchToken);
                        if (source != null && saved <= 0)
                            throw new InvalidOperationException($"遥测规则 {ruleid} 未能保存执行事件。");
                    }
                }
                var flows = _allFlows.Where(c => c.FlowType != "label").ToList();
                var start = flows.FirstOrDefault(c => c.FlowType == "bpmn:StartEvent");

                if (start == null)
                {
                    if (source != null || SonnetDbWriteRecovery.IsEnabled)
                        throw new InvalidOperationException($"规则链 {ruleid} 缺少启动节点。");

                    _allflowoperation.Add(new FlowOperation()
                    {
                        OperationId = Guid.NewGuid(),
                        bpmnid = "",
                        AddDate = DateTime.UtcNow,
                        FlowRule = rule,
                        Flow = start,
                        Data = JsonObjectSerializer.Serialize(data),
                        NodeStatus = 1,
                        OperationDesc = "未能找到启动节点",
                        Step = 1,
                        BaseEvent = @event
                    });

                    return _allflowoperation;
                }
                var startoperation = new FlowOperation()
                {
                    OperationId = Guid.NewGuid(),
                    bpmnid = start.bpmnid,
                    AddDate = DateTime.UtcNow,
                    FlowRule = rule,
                    Flow = start,
                    Data = JsonObjectSerializer.Serialize(data),
                    NodeStatus = 1,
                    OperationDesc = "进入开始节点",
                    Step = 1,
                    BaseEvent = @event
                };

                _allflowoperation.Add(startoperation);
                //从“开始节点”上链接的线节点对象进行规则判断，通过线对象上的规则才能进行后续逻辑
                var nextflows = await ProcessCondition(_allFlows, start.FlowId, data);
                //获取到的通过规则判断的后续节点列表
                if (nextflows != null)
                {
                    var step = startoperation.Step + 1;
                    foreach (var item in nextflows)
                    {
                        var flowOperation = new FlowOperation()
                        {
                            OperationId = Guid.NewGuid(),
                            AddDate = DateTime.UtcNow,
                            FlowRule = rule,
                            BaseEvent = @event,
                            Flow = item,
                            Data = JsonObjectSerializer.Serialize(data),
                            NodeStatus = 1,
                            OperationDesc = "Condition（" + (string.IsNullOrEmpty(item.Conditionexpression)
                                ? "Empty Condition"
                                : item.Conditionexpression) + ")",
                            Step = step,
                            bpmnid = item.bpmnid,
                        };

                        _allflowoperation.Add(flowOperation);
                        //执行节点逻辑
                        await ProcessCoreAsync(_allFlows, _allflowoperation, flowOperation.OperationId, data, deviceId, source != null);
                    }
                    return _allflowoperation;
                }
            }
            else if (source != null || SonnetDbWriteRecovery.IsEnabled)
            {
                throw new InvalidOperationException($"找不到有效的规则链 {ruleid}。");
            }
            return null;
        }

        /// <summary>整图和单节点执行都要求有效的租户、客户以及两者间的持久化归属。</summary>
        private static IQueryable<FlowRule> RulesWithActiveOwnership(ApplicationDbContext context)
            => context.FlowRules.Where(r => r.Tenant != null && r.Tenant.Id != Guid.Empty && !r.Tenant.Deleted
                && r.Customer != null && r.Customer.Id != Guid.Empty && !r.Customer.Deleted
                && r.Customer.Tenant.Id == r.Tenant.Id);

        /// <summary>按新键缓存带归属的定义，避免复用缺少租户或客户标识的旧图。</summary>
        private async Task<CacheValue<CachedFlowRule>> GetFlowRule(Guid ruleid)
        {
            return await _caching.GetAsync($"RunFlowRules_v4_{ruleid}", () => LoadFlowRuleAsync(ruleid),
                TimeSpan.FromSeconds(_setting.RuleCachingExpiration));
        }

        /// <summary>从数据库读取本轮执行使用的定义和启用节点，不沿用旧绑定对应的缓存内容。</summary>
        private async Task<CachedFlowRule> LoadFlowRuleAsync(Guid ruleid)
        {
            using var scope = _scopeFactor.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rule = await RulesWithActiveOwnership(context).AsNoTracking().Where(c => c.RuleId == ruleid)
                .Select(c => new { Rule = c, TenantId = c.Tenant.Id, CustomerId = c.Customer.Id })
                .FirstOrDefaultAsync();
            var flows = rule == null ? new List<Flow>() : await context.Flows.AsNoTracking()
                .Where(c => c.FlowRule.RuleId == ruleid && c.FlowStatus > 0
                    && c.Tenant.Id == rule.TenantId && c.Customer.Id == rule.CustomerId
                    && c.Tenant.Id == c.FlowRule.Tenant.Id && c.Customer.Id == c.FlowRule.Customer.Id
                    && c.Customer.Tenant.Id == c.Tenant.Id && !c.Tenant.Deleted && !c.Customer.Deleted).ToListAsync();
            _logger.LogInformation("读取规则链 {RuleId}，子流程共计 {Count}", ruleid, flows.Count);
            return new CachedFlowRule(rule?.Rule, flows, rule?.TenantId ?? Guid.Empty, rule?.CustomerId ?? Guid.Empty);
        }

        /// <summary>沿用普通规则入口的节点调度，外部调用提供的业务号不赋予回执执行身份。</summary>
        public Task Process(List<Flow> _allFlows, List<FlowOperation> _allflowoperation, Guid operationid, object data, Guid deviceId)
            => ProcessCoreAsync(_allFlows, _allflowoperation, operationid, data, deviceId, false);

        /// <summary>仅在逐点回执路径将确定的动作标识传给执行器。同一节点循环调用按出现次数区分。</summary>
        private async Task ProcessCoreAsync(List<Flow> _allFlows, List<FlowOperation> _allflowoperation,
            Guid operationid, object data, Guid deviceId, bool receipt)
        {
            var peroperation = _allflowoperation.FirstOrDefault(c => c.OperationId == operationid);
            if (peroperation != null)
            {
                if (peroperation.Step > this._maximumiteration)
                {
                    peroperation.OperationDesc = "Maximum iteration depth has been reached";
                    peroperation.NodeStatus = 3;
                    return;
                }

                var flow = _allFlows.FirstOrDefault(c => c.bpmnid == peroperation.Flow.TargetId && c.FlowType != "label");
                if (receipt && flow == null)
                    throw new InvalidOperationException($"遥测规则找不到目标节点 {peroperation.Flow.TargetId}。");
                switch (flow.FlowType)
                {
                    //线节点对象
                    case "bpmn:SequenceFlow":
                        {
                            var step = peroperation.Step + 1;
                            var operation = new FlowOperation()
                            {
                                OperationId = Guid.NewGuid(),
                                AddDate = DateTime.UtcNow,
                                FlowRule = peroperation.BaseEvent.FlowRule,
                                Flow = flow,
                                Data = JsonObjectSerializer.Serialize(data),
                                NodeStatus = 1,
                                OperationDesc = "Condition（" + (string.IsNullOrEmpty(flow.Conditionexpression)
                                    ? "Empty Condition"
                                    : flow.Conditionexpression) + ")",
                                Step = step,
                                bpmnid = flow.bpmnid,
                                BaseEvent = peroperation.BaseEvent
                            };
                            _allflowoperation.Add(operation);
                            await ProcessCoreAsync(_allFlows, _allflowoperation, operation.OperationId, data, deviceId, receipt);

                        }

                        break;
                    //中间执行器和脚本节点
                    case "bpmn:Task":
                        {
                            var step = peroperation.Step + 1;
                            var taskoperation = new FlowOperation()
                            {
                                OperationId = Guid.NewGuid(),
                                bpmnid = flow.bpmnid,
                                AddDate = DateTime.UtcNow,
                                FlowRule = peroperation.BaseEvent.FlowRule,
                                Flow = flow,
                                Data = JsonObjectSerializer.Serialize(data),
                                NodeStatus = 1,
                                OperationDesc = "Run" + flow.NodeProcessScriptType + "Task:" + flow.Flowname,
                                Step = step,
                                BaseEvent = peroperation.BaseEvent
                            };
                            _allflowoperation.Add(taskoperation);
                            if (!CanExecuteNode(flow))
                            {
                                taskoperation.NodeStatus = 2;
                                taskoperation.OperationDesc = RuleScriptPolicy.Denied;
                                _logger.LogWarning("拒绝未审批的脚本节点 {FlowId}", flow.FlowId);
                                if (receipt) throw new UnauthorizedAccessException(RuleScriptPolicy.Denied);
                                return;
                            }

                            //脚本处理
                            if (!string.IsNullOrEmpty(flow.NodeProcessScriptType) && (!string.IsNullOrEmpty(flow.NodeProcessScript) || !string.IsNullOrEmpty(flow.NodeProcessClass)))
                            {
                                var scriptsrc = flow.NodeProcessScript;

                                dynamic obj = null;
                                switch (flow.NodeProcessScriptType)
                                {
                                    case "executor":

                                        if (!string.IsNullOrEmpty(flow.NodeProcessClass))
                                        {
                                            var executor = _helper.FindActionType(flow.NodeProcessClass);
                                            if (executor != null)
                                            {
                                                try
                                                {
                                                    //执行器入口 Input上一个节点向当前节点的传参，DeviceId设备编号，ExecutorConfig当前节点在设计时的配置内容
                                                    var result = await _helper.ExecuteScopedAsync(executor, new TaskActionInput()
                                                    {
                                                        Input = taskoperation.Data,
                                                        TenantId = taskoperation.BaseEvent.Tenant?.Id ?? Guid.Empty,
                                                        CustomerId = taskoperation.BaseEvent.Customer?.Id ?? Guid.Empty,
                                                        DeviceId = deviceId,
                                                        ActionId = receipt ? TelemetryRuleSource.ActionId(taskoperation.BaseEvent.Bizid,
                                                            flow.FlowId, _allflowoperation.Count(op => op.Flow?.FlowId == flow.FlowId)) : null,
                                                        ExecutorConfig = flow.NodeProcessParams,
                                                    }
                                                    );

                                                    _logger.Log(LogLevel.Information, "执行器" + flow.NodeProcessClass + "已完成处理");
                                                    obj = result.DynamicOutput;
                                                    taskoperation.OperationDesc += "\r\n" + result.ExecutionInfo;
                                                    if (!result.ExecutionStatus)
                                                    {
                                                        taskoperation.NodeStatus = 2;
                                                        string info = JsonObjectSerializer.Serialize(result.DynamicOutput);
                                                        _logger.Log(LogLevel.Information, "执行器执行失败：" + result.ExecutionInfo + "\r\n" + flow.NodeProcessClass + "未能正确处理:" + info);
                                                        return;
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    _logger.Log(LogLevel.Information, "执行器" + flow.NodeProcessClass + "未能正确处理:" + ex.Source);

                                                    taskoperation.OperationDesc += "\r\n" + ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                    return;
                                                }
                                            }
                                            else
                                            {
                                                _logger.Log(LogLevel.Warning, "脚本执行异常,未能实例化执行器");
                                                taskoperation.OperationDesc += "\r\n" + "脚本执行异常,未能实例化执行器";
                                                taskoperation.NodeStatus = 2;
                                                return;
                                            }
                                        }
                                        break;

                                    case "python":
                                        {
                                            await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                            {
                                                var pse = actionScope.ServiceProvider.GetRequiredService<PythonScriptEngine>();
                                                try
                                                {
                                                    string result = pse.Do(scriptsrc, taskoperation.Data);
                                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                                }
                                                catch (Exception ex)
                                                {

                                                    _logger.Log(LogLevel.Warning, "python脚本执行异常");
                                                    taskoperation.OperationDesc += ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                }
                                            }
                                        }
                                        break;

                                    case "sql":
                                        {
                                            await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                            {
                                                var pse = actionScope.ServiceProvider.GetRequiredService<SQLEngine>();
                                                try
                                                {
                                                    string result = pse.Do(scriptsrc, taskoperation.Data);
                                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                                }
                                                catch (Exception ex)
                                                {

                                                    _logger.Log(LogLevel.Warning, "sql脚本执行异常");
                                                    taskoperation.OperationDesc += ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                }
                                            }
                                        }

                                        break;

                                    case "lua":
                                        {

                                            await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                            {
                                                var lua = actionScope.ServiceProvider.GetRequiredService<LuaScriptEngine>();
                                                try
                                                {
                                                    string result = lua.Do(scriptsrc, taskoperation.Data);
                                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                                }
                                                catch (Exception ex)
                                                {

                                                    _logger.Log(LogLevel.Warning, "lua脚本执行异常");
                                                    taskoperation.OperationDesc += ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                }
                                            }

                                        }
                                        break;

                                    case "javascript":
                                        {

                                            await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                            {
                                                var js = actionScope.ServiceProvider.GetRequiredService<JavaScriptEngine>();
                                                try
                                                {
                                                    string result = js.Do(scriptsrc, taskoperation.Data);
                                                    obj = JsonObjectSerializer.DeserializeUntyped(result);

                                                }
                                                catch (Exception ex)
                                                {

                                                    _logger.Log(LogLevel.Warning, "javascript脚本执行异常");
                                                    taskoperation.OperationDesc += ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                }

                                            }
                                        }
                                        break;

                                    case "csharp":
                                        {
                                            await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                            {
                                                var js = actionScope.ServiceProvider.GetRequiredService<CSharpScriptEngine>();

                                                try
                                                {

                                                    string result = js.Do(scriptsrc, taskoperation.Data);
                                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                                }
                                                catch (Exception ex)
                                                {

                                                    _logger.Log(LogLevel.Warning, "csharp脚本执行异常");
                                                    _logger.Log(LogLevel.Warning, ex.Message);
                                                    taskoperation.OperationDesc += ex.Message;
                                                    taskoperation.NodeStatus = 2;
                                                }


                                            }
                                        }
                                        break;
                                }

                                if (obj != null)
                                {
                                    var next = await ProcessCondition(_allFlows, taskoperation.Flow.FlowId, obj);
                                    var cstep = taskoperation.Step + 1;
                                    foreach (var item in next)
                                    {
                                        var flowOperation = new FlowOperation()
                                        {
                                            OperationId = Guid.NewGuid(),
                                            AddDate = DateTime.UtcNow,
                                            FlowRule = peroperation.BaseEvent.FlowRule,
                                            Flow = item,
                                            Data = JsonObjectSerializer.Serialize(obj),
                                            NodeStatus = 1,
                                            OperationDesc = "Execute（" +
                                                            (string.IsNullOrEmpty(item.Conditionexpression)
                                                                ? "Empty Condition"
                                                                : item.Conditionexpression) + ")",
                                            Step = cstep,
                                            bpmnid = item.bpmnid,
                                            BaseEvent = taskoperation.BaseEvent
                                        };
                                        _allflowoperation.Add(flowOperation);
                                        await ProcessCoreAsync(_allFlows, _allflowoperation, flowOperation.OperationId, obj, deviceId, receipt);
                                    }
                                }
                                else
                                {

                                    taskoperation.NodeStatus = 2;
                                    _logger.Log(LogLevel.Warning, "脚本未能顺利执行");
                                }
                            }
                            else
                            {
                                var next = await ProcessCondition(_allFlows, taskoperation.Flow.FlowId, data);
                                var cstep = taskoperation.Step + 1;
                                foreach (var item in next)
                                {
                                    var flowOperation = new FlowOperation()
                                    {
                                        OperationId = Guid.NewGuid(),
                                        AddDate = DateTime.UtcNow,
                                        FlowRule = peroperation.BaseEvent.FlowRule,
                                        Flow = item,
                                        Data = JsonObjectSerializer.Serialize(data),
                                        NodeStatus = 1,
                                        OperationDesc = "Execute（" + (string.IsNullOrEmpty(item.Conditionexpression)
                                            ? "Empty Condition"
                                            : item.Conditionexpression) + ")",
                                        Step = cstep,
                                        bpmnid = item.bpmnid,
                                        BaseEvent = taskoperation.BaseEvent
                                    };
                                    _allflowoperation.Add(flowOperation);
                                    await ProcessCoreAsync(_allFlows, _allflowoperation, flowOperation.OperationId, data, deviceId, receipt);
                                }
                            }
                        }

                        break;
                    //结束节点
                    case "bpmn:EndEvent":


                        var end = new FlowOperation();
                        end.BuildFlowOperation(peroperation, flow);
                        end.OperationId = Guid.NewGuid();
                        end.bpmnid = flow.bpmnid;
                        end.AddDate = DateTime.UtcNow;
                        end.FlowRule = peroperation.BaseEvent.FlowRule;
                        end.Flow = flow;
                        end.Data = JsonObjectSerializer.Serialize(data);
                        end.NodeStatus = 1;
                        end.OperationDesc = "处理完成";
                        end.Step = 1 + _allflowoperation.Max(c => c.Step);
                        end.BaseEvent = peroperation.BaseEvent;
                        _allflowoperation.Add(end);

                        _logger.Log(LogLevel.Warning, "规则链执行完成");

                        break;

                    //没有终结点的节点必须留个空标签
                    case "label":

                        break;

                    case "bpmn:Lane":

                        break;

                    case "bpmn:Participant":

                        break;

                    case "bpmn:DataStoreReference":

                        break;

                    case "bpmn:SubProcess":

                        break;

                    default:
                        {
                            if (receipt)
                                throw new InvalidOperationException($"遥测规则不支持目标节点类型 {flow.FlowType}。");
                            break;
                        }
                }
            }
        }
        /// <summary>
        /// 调用规则引擎，判断当前节点后的连线中的规则是否通过校验，如果验证为真则返回满足条件的线对应的目标节点
        /// </summary>
        /// <param name="_allFlows">所有的节点</param>
        /// <param name="flowId">当前节点</param>
        /// <param name="data">进入到当前节点的数据传参</param>
        /// <returns></returns>
        public async Task<List<Flow>> ProcessCondition(List<Flow> _allFlows, Guid flowId, object data)
        {

            var tt = data.GetType();
            var emptyflow = new List<Flow>();
            //根据节点Id获取节点信息
            var flow = _allFlows.FirstOrDefault(c => c.FlowId == flowId);
            if (flow != null)
            {
                //根据节点Id获取到当前节点与以后节点的线对象列表（一个节点可以存在很多线对象关联到下一级节点）
                var flows = _allFlows.Where(c => c.SourceId == flow?.bpmnid).ToList();
                //没有逻辑的线节点对象
                emptyflow = flows.Where(c => c.Conditionexpression == string.Empty || c.Conditionexpression == null).ToList() ?? new List<Flow>();
                var tasks = new BaseRuleTask()
                {
                    Name = flow.Flowname,
                    Eventid = flow.bpmnid,
                    id = flow.bpmnid,
                    outgoing = new EditableList<BaseRuleFlow>()
                };
                foreach (var item in flows.Except(emptyflow))//排除掉没有逻辑的线节点
                {
                    var rule = new BaseRuleFlow();
                    rule.id = item.bpmnid;
                    rule.Name = item.bpmnid;
                    rule.Eventid = item.bpmnid;
                    rule.Expression = item.Conditionexpression;
                    tasks.outgoing.Add(rule);
                }
                if (tasks.outgoing.Count > 0)
                {
                    SimpleFlowExcutor flowExcutor = new SimpleFlowExcutor();
                    var ruleParams = NormalizeRuleInput(data);
                    if (data == null || ruleParams != null)
                    {
                        await ExecuteConditions(flowExcutor, tasks, ruleParams, flows, emptyflow);
                    }
                    else
                    {
                        _logger.LogWarning("规则链 {FlowId} 收到未预期的数据类型 {DataType}", flowId, data.GetType().Name);
                    }
                }
            }
            else
            {
                _logger.LogWarning("规则条件没有找到流程，流程 ID {FlowId}", flowId);
            }
            return emptyflow;
        }

        private static async Task ExecuteConditions(SimpleFlowExcutor flowExcutor, BaseRuleTask tasks, object ruleParams, List<Flow> flows, List<Flow> matchedFlows)
        {
            var result = await flowExcutor.Excute(new FlowExcuteEntity()
            {
                Params = ruleParams,
                Task = tasks,
            });

            foreach (var item in result.Where(c => c.IsSuccess))
            {
                var nextflow = flows.FirstOrDefault(a => a.bpmnid == item.Rule.SuccessEvent);
                matchedFlows.Add(nextflow);
            }
        }

        private static object NormalizeRuleInput(object data)
        {
            return data switch
            {
                null => null,
                JsonNode node => node.ToClrObject(),
                JsonElement element => element.ToClrObject(),
                IDictionary<string, object> dictionary when data is not ExpandoObject => ToExpandoObject(dictionary),
                _ => data
            };
        }

        private static ExpandoObject ToExpandoObject(IDictionary<string, object> dictionary)
        {
            var expando = new ExpandoObject();
            var target = (IDictionary<string, object>)expando;
            foreach (var item in dictionary)
            {
                target[item.Key] = item.Value;
            }

            return expando;
        }

        public async Task<ScriptTestResult> TestScript(Guid ruleid, Guid flowId, string data)
        {
            var definition = await LoadFlowRuleAsync(ruleid);
            if (definition.Rule != null)
            {
                var flow = definition.Flows.FirstOrDefault(c => c.FlowId == flowId);
                if (flow != null && !CanExecuteNode(flow)) throw new UnauthorizedAccessException(RuleScriptPolicy.Denied);

                if (!string.IsNullOrEmpty(flow?.NodeProcessScriptType) &&
                    (!string.IsNullOrEmpty(flow.NodeProcessScript) || !string.IsNullOrEmpty(flow.NodeProcessClass)))
                {
                    var scriptsrc = flow.NodeProcessScript;

                    dynamic obj = null;

                    switch (flow.NodeProcessScriptType)
                    {
                        case "executor":

                            if (!string.IsNullOrEmpty(flow.NodeProcessClass))
                            {
                                var executor = _helper.FindActionType(flow.NodeProcessClass);
                                if (executor != null)
                                {
                                    try
                                    {
                                        var result = await _helper.ExecuteScopedAsync(executor, new TaskActionInput()
                                        {
                                            Input = data,
                                            TenantId = definition.TenantId,
                                            CustomerId = definition.CustomerId,
                                            ExecutorConfig = flow.NodeProcessParams,
                                            DeviceId = Guid.Empty
                                        });
                                        obj = result.DynamicOutput;
                                    }
                                    catch (Exception ex)
                                    {
                                        _logger.LogWarning(ex, "执行规则节点失败，节点类型 {NodeType}，异常类型 {ExceptionType}", flow.NodeProcessClass, ex.GetType().Name);
                                    }
                                }
                                else
                                {
                                    _logger.LogWarning("未找到规则节点类型 {NodeType}", flow.NodeProcessClass);
                                }
                            }
                            break;

                        case "python":
                            {
                                await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                {
                                    var pse = actionScope.ServiceProvider.GetRequiredService<PythonScriptEngine>();
                                    string result = pse.Do(scriptsrc, data);
                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                }
                            }
                            break;

                        case "sql":
                            {
                                await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                {
                                    var pse = actionScope.ServiceProvider.GetRequiredService<SQLEngine>();
                                    string result = pse.Do(scriptsrc, data);
                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                }
                            }

                            break;

                        case "lua":
                            {
                                await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                {
                                    var lua = actionScope.ServiceProvider.GetRequiredService<LuaScriptEngine>();
                                    string result = lua.Do(scriptsrc, data);
                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                }
                            }
                            break;

                        case "javascript":
                            {
                                await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                {
                                    var js = actionScope.ServiceProvider.GetRequiredService<JavaScriptEngine>();
                                    string result = js.Do(scriptsrc, data);
                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                }
                            }
                            break;

                        case "csharp":
                            {
                                await using (var actionScope = _scopeFactor.CreateAsyncScope())
                                {
                                    var js = actionScope.ServiceProvider.GetRequiredService<CSharpScriptEngine>();
                                    string result = js.Do(scriptsrc, data);
                                    obj = JsonObjectSerializer.DeserializeUntyped(result);
                                }
                            }
                            break;
                    }

                    if (obj != null)
                    {
                        return new ScriptTestResult() { Data = obj, IsExecuted = true };
                    }
                }
            }

            return new ScriptTestResult() { Data = null, IsExecuted = false }; ;
        }

        public async Task<ConditionTestResult> TestCondition(Guid ruleid, Guid flowId, dynamic data)
        {
            var definition = await LoadFlowRuleAsync(ruleid);
            if (definition.Rule != null)
            {
                var _allFlows = definition.Flows;
                var flow = _allFlows.FirstOrDefault(c => c.FlowId == flowId);
                if (flow == null) return null;
                var flows = _allFlows.Where(c => c.SourceId == flow.bpmnid).ToList();
                var emptyflow = flows.Where(c => c.Conditionexpression == string.Empty).ToList() ?? new List<Flow>();
                var tasks = new BaseRuleTask()
                {
                    Name = flow.Flowname,
                    Eventid = flow.bpmnid,
                    id = flow.bpmnid,
                    outgoing = new EditableList<BaseRuleFlow>()
                };
                foreach (var item in flows.Except(emptyflow))
                {
                    var rule = new BaseRuleFlow();
                    rule.id = item.bpmnid;
                    rule.Name = item.bpmnid;
                    rule.Eventid = item.bpmnid;
                    rule.Expression = item.Conditionexpression;
                    tasks.outgoing.Add(rule);
                }
                if (tasks.outgoing.Count > 0)
                {
                    SimpleFlowExcutor flowExcutor = new SimpleFlowExcutor();
                    var result = await flowExcutor.Excute(new FlowExcuteEntity()
                    {
                        Params = data,
                        Task = tasks,
                    });
                    var next = result.Where(c => c.IsSuccess).ToList();
                    foreach (var item in next)
                    {
                        var nextflow = flows.FirstOrDefault(a => a.bpmnid == item.Rule.SuccessEvent);
                        emptyflow.Add(nextflow);
                    }
                }
                return new ConditionTestResult { Failed = flows.Except(emptyflow).ToList(), Passed = emptyflow };
            }
            else
            {
                return null;
            }
        }
    }
}
