using System.Text;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Extensions;
using Microsoft.Extensions.Options;
using SonnetDB.Data.Mq;

namespace IoTSharp.EventBus.SonnetMQ;

public sealed class SonnetMqPublisher : IPublisher
{
    private static readonly IReadOnlyDictionary<string, string> JsonHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["content-type"] = "application/json"
    };

    private readonly SndbMqClient _client;
    private readonly SonnetMqActiveEventCoalescer _activeCoalescer;
    private readonly DashboardTrendCounters? _trend;
    private readonly string _consumerGroup;

    /// <summary>保留既有构造签名，直接创建时按默认消费组统计。</summary>
    public SonnetMqPublisher(SndbMqClient client, SonnetMqActiveEventCoalescer activeCoalescer, DashboardTrendCounters? trend = null)
        : this(Options.Create(new SonnetMqEventBusOptions()), client, activeCoalescer, trend)
    {
    }

    /// <summary>使用与后台消费者相同的消费组，避免其他组的进度掩盖积压。</summary>
    public SonnetMqPublisher(IOptions<SonnetMqEventBusOptions> options, SndbMqClient client,
        SonnetMqActiveEventCoalescer activeCoalescer, DashboardTrendCounters? trend = null)
    {
        _client = client;
        _activeCoalescer = activeCoalescer;
        _trend = trend;
        _consumerGroup = options.Value.ConsumerGroup;
    }

    /// <summary>按配置组位点汇总已确认和仍可拉取的消息，订阅数保留各主题的所有组。</summary>
    public async Task<EventBusMetrics> GetMetrics()
    {
        var metrics = new EventBusMetrics();
        foreach (var subscription in SonnetMqEventBusTopics.Subscriptions)
        {
            var stats = await _client.GetStatsAsync(subscription.Topic);
            long next = Math.Max(0, stats.NextOffset);
            long retainedStart = next - Math.Clamp(stats.MessageCount, 0, next);
            long received = Math.Clamp(stats.ConsumerOffsets.GetValueOrDefault(_consumerGroup), 0, next);
            // 裁剪掉的消息不能再消费。缺少位点时也不能把被裁剪的历史当作已确认。
            long pending = next - Math.Max(received, retainedStart);
            metrics.PublishedSucceeded = AddCount(metrics.PublishedSucceeded, next);
            metrics.ReceivedSucceeded = AddCount(metrics.ReceivedSucceeded, received);
            metrics.PendingMessages = AddCount(metrics.PendingMessages, pending);
            metrics.Subscribers = AddCount(metrics.Subscribers, stats.ConsumerOffsets.Count);
        }

        return metrics;
    }

    /// <summary>现有指标契约使用 Int32，跨主题累加达到上限后保持最大值。</summary>
    private static int AddCount(int total, long count)
        => count >= int.MaxValue - total ? int.MaxValue : total + (int)count;

    public Task PublishCreateDevice(Guid devid)
        => PublishAsync(SonnetMqEventBusTopics.CreateDevice, devid, devid);

    public Task PublishDeleteDevice(Guid devid)
        => PublishAsync(SonnetMqEventBusTopics.DeleteDevice, devid, devid);

    public Task PublishAttributeData(PlayloadData msg)
        => PublishAsync(SonnetMqEventBusTopics.AttributeData, msg, msg.DeviceId, DashboardTrendCounters.ReportKind.Attribute);

    public Task PublishTelemetryData(PlayloadData msg)
        => PublishAsync(SonnetMqEventBusTopics.TelemetryData, msg, msg.DeviceId, DashboardTrendCounters.ReportKind.Telemetry);

    public Task PublishConnect(Guid devid, ConnectStatus devicestatus)
        => PublishAsync(SonnetMqEventBusTopics.Connect, new DeviceConnectStatus(devid, devicestatus), devid);

    /// <summary>活动通知确认成功后才开始合并同状态的后续观测。</summary>
    public async Task PublishActive(Guid devid, ActivityStatus activity)
    {
        await _activeCoalescer.PublishAsync(devid, activity, PublishActivityAsync).ConfigureAwait(false);
    }

    private Task PublishActivityAsync(DeviceActivityStatus status)
        => PublishAsync(SonnetMqEventBusTopics.Active, status, status.DeviceId);

    public Task PublishDeviceAlarm(CreateAlarmDto alarmDto)
        => PublishAsync(SonnetMqEventBusTopics.Alarm, alarmDto, DashboardTrendCounters.AlarmDeviceId(alarmDto));

    private async Task PublishAsync<T>(string topic, T message, Guid deviceId,
        DashboardTrendCounters.ReportKind report = DashboardTrendCounters.ReportKind.Other)
    {
        byte[] payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(message));
        await _client.PublishAsync(topic, payload, JsonHeaders);
        _trend?.RecordReceived(deviceId, report);
    }
}
