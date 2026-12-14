using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IoTSharp.EventBus.SonnetMQ;

public sealed class SonnetMqActiveEventCoalescer
{
    private const int MaxDeviceStates = 32_768;
    private const int MaxPendingPerDevice = 256;
    private const int DeviceWaitMilliseconds = 30_000;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SonnetMqActiveEventCoalescer> _logger;
    private readonly SonnetMqEventBusOptions _options;
    private readonly object _lifetimeLock = new();
    private readonly Dictionary<Guid, ActivePublishState> _states = new();
    private readonly LinkedList<Guid> _idle = new();

    public SonnetMqActiveEventCoalescer(
        IServiceScopeFactory scopeFactory,
        IOptions<SonnetMqEventBusOptions> options,
        ILogger<SonnetMqActiveEventCoalescer> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>兼容原有调用方，记录调用方已确认的活动事件。需要等待队列确认时使用 PublishAsync。</summary>
    public ValueTask<DeviceActivityStatus?> RecordAsync(
        Guid deviceId,
        ActivityStatus activity,
        CancellationToken cancellationToken = default)
        => PublishAsync(deviceId, activity, static _ => Task.CompletedTask, cancellationToken);

    /// <summary>同一设备按顺序等待发布结果，只有确认成功后才能合并窗口内的相同状态。</summary>
    /// <param name="deviceId">设备标识。</param>
    /// <param name="activity">本次观测的活动状态。</param>
    /// <param name="publish">等待队列确认的发布操作，异常原样传播。</param>
    /// <param name="cancellationToken">取消排队或设备超时配置查询。</param>
    /// <returns>本次确认的活动事件，窗口内已合并的事件返回空。</returns>
    public async ValueTask<DeviceActivityStatus?> PublishAsync(
        Guid deviceId,
        ActivityStatus activity,
        Func<DeviceActivityStatus, Task> publish,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        cancellationToken.ThrowIfCancellationRequested();
        var (state, entrance, eventTimeUtc) = RentState(deviceId, cancellationToken);
        var entered = false;
        try
        {
            entered = await entrance.ConfigureAwait(false);
            if (!entered)
                throw new TimeoutException("等待同一设备的活动发布确认超时。");
            var window = await GetCoalesceWindowAsync(deviceId, state, cancellationToken).ConfigureAwait(false);
            if (state.ConfirmedActivity == activity && eventTimeUtc - state.LastPublishedAtUtc < window)
                return null;

            var status = new DeviceActivityStatus(deviceId, activity, eventTimeUtc);
            // 反转通知的确认也可能丢失。结果未知时由下一次真实观测纠正，不能沿用旧状态抑制重发。
            state.ConfirmedActivity = null;
            await publish(status).ConfigureAwait(false);
            state.ConfirmedActivity = activity;
            state.LastPublishedAtUtc = eventTimeUtc;
            return status;
        }
        finally
        {
            if (entered)
                state.Gate.Release();
            lock (_lifetimeLock)
            {
                if (--state.Users == 0)
                    _idle.AddLast(state.IdleNode);
            }
        }
    }

    /// <summary>只在维护索引时持锁，查询与发布互不阻塞其他设备。正在等待或发布的条目不可淘汰。</summary>
    private (ActivePublishState State, Task<bool> Entrance, DateTime ObservedUtc) RentState(
        Guid deviceId, CancellationToken cancellationToken)
    {
        lock (_lifetimeLock)
        {
            if (!_states.TryGetValue(deviceId, out var state))
            {
                if (_states.Count >= MaxDeviceStates)
                {
                    var oldest = _idle.First ?? throw new InvalidOperationException("设备活动发布并发已达上限。");
                    _idle.RemoveFirst();
                    _states.Remove(oldest.Value, out var evicted);
                    evicted!.Gate.Dispose();
                }
                state = new ActivePublishState(deviceId);
                _states.Add(deviceId, state);
            }
            else if (state.Users == 0)
            {
                _idle.Remove(state.IdleNode);
            }
            if (state.Users >= MaxPendingPerDevice)
                throw new InvalidOperationException("同一设备的活动发布等待数已达上限。");
            // 领取条目和登记等待在同一个短临界区完成，避免状态反转抢在前一个请求之前入队。
            var entrance = state.Gate.WaitAsync(DeviceWaitMilliseconds, cancellationToken);
            state.Users++;
            return (state, entrance, DateTime.UtcNow);
        }
    }

    /// <summary>在设备专属发布锁内复用超时配置，缓存与活动状态一起淘汰。</summary>
    private async ValueTask<TimeSpan> GetCoalesceWindowAsync(Guid deviceId, ActivePublishState state, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        if (state.ExpiresAtUtc > now)
            return state.Window;

        var window = TimeSpan.FromSeconds(Math.Max(1, _options.ActiveCoalesceDefaultSeconds));
        try
        {
            using var scope = _scopeFactory.CreateScope();
            using var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var timeoutSeconds = await dbContext.Device
                .AsNoTracking()
                .Where(device => device.Id == deviceId && !device.Deleted)
                .Select(device => (int?)device.Timeout)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            if (timeoutSeconds is > 0)
            {
                window = TimeSpan.FromSeconds(timeoutSeconds.Value);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load device active coalesce timeout. DeviceId={DeviceId}", deviceId);
        }

        state.Window = window;
        state.ExpiresAtUtc = now.AddSeconds(Math.Max(1, _options.ActiveTimeoutCacheSeconds));
        return window;
    }

    private sealed class ActivePublishState(Guid deviceId)
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly LinkedListNode<Guid> IdleNode = new(deviceId);
        public int Users { get; set; }
        public ActivityStatus? ConfirmedActivity { get; set; }
        public DateTime LastPublishedAtUtc { get; set; }
        public TimeSpan Window { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }
}
