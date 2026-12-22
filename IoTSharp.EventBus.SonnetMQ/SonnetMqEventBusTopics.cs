namespace IoTSharp.EventBus.SonnetMQ;

internal static class SonnetMqEventBusTopics
{
    public const string AttributeData = "iotsharp.services.datastream.attributedata";
    public const string TelemetryData = SonnetMqPartitionLayout.Telemetry;
    public const string TelemetryRecovery = TelemetryData + ".recovery";
    public const string Alarm = "iotsharp.services.datastream.alarm";
    public const string CreateDevice = "iotsharp.services.platform.createdevice";
    public const string DeleteDevice = "iotsharp.services.platform.deletedevice";
    public const string Connect = "iotsharp.services.platform.connect";
    public const string Active = "iotsharp.services.platform.active";

    /// <summary>不在运行中调整分区数。设备主键对整个平台唯一，设备迁移租户时也不会改变消息顺序。</summary>
    internal static int Partition(Guid deviceId, int count)
        => SonnetMqPartitionLayout.Partition(deviceId, count);

    internal static void ValidateCount(int count)
        => SonnetMqPartitionLayout.ValidateCount(count);

    private static string Name(string topic, int count, int index)
        => SonnetMqPartitionLayout.Name(topic, count, index);

    /// <summary>仅遥测和属性按设备稳定路由。未启用时严格保留旧主题和原摄取身份。</summary>
    internal static string Route(string topic, Guid deviceId, SonnetMqEventBusOptions options)
    {
        if (options.DataPartitions == 1 || topic is not (TelemetryData or AttributeData))
            return topic;
        return Name(topic, options.DataPartitions, Partition(deviceId, options.DataPartitions));
    }

    /// <summary>同一套主题清单用于生产端、消费端和监控端。受保护分区不使用独立重投消费者。</summary>
    internal static IReadOnlyList<SonnetMqSubscription> GetSubscriptions(SonnetMqEventBusOptions options)
    {
        int count = options.DataPartitions;
        ValidateCount(count);
        if (count == 1)
            return Subscriptions;
        var list = new List<SonnetMqSubscription>(2 * count + 6);
        foreach (var source in Subscriptions)
        {
            if (source.Topic is not (TelemetryData or AttributeData))
                list.Add(source);
            else
                for (int i = 0; i < count; i++)
                    list.Add(new SonnetMqSubscription(Name(source.Topic, count, i), source.Kind));
        }
        return list;
    }

    public static IReadOnlyList<SonnetMqSubscription> Subscriptions { get; } =
    [
        new(AttributeData, SonnetMqEventKinds.AttributeData),
        new(TelemetryData, SonnetMqEventKinds.TelemetryData),
        new(TelemetryRecovery, SonnetMqEventKinds.TelemetryRecovery),
        new(Alarm, SonnetMqEventKinds.Alarm),
        new(CreateDevice, SonnetMqEventKinds.CreateDevice),
        new(DeleteDevice, SonnetMqEventKinds.DeleteDevice),
        new(Connect, SonnetMqEventKinds.Connect),
        new(Active, SonnetMqEventKinds.Active)
    ];
}

internal static class SonnetMqEventKinds
{
    public const string AttributeData = "attribute-data";
    public const string TelemetryData = "telemetry-data";
    public const string TelemetryRecovery = "telemetry-recovery";
    public const string Alarm = "alarm";
    public const string CreateDevice = "create-device";
    public const string DeleteDevice = "delete-device";
    public const string Connect = "connect";
    public const string Active = "active";
}

internal sealed record SonnetMqSubscription(string Topic, string Kind);
