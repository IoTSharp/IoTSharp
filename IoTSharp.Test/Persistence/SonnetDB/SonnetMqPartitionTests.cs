using System;
using System.IO;
using System.Linq;
using IoTSharp.EventBus.SonnetMQ;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>主题是持久化身份的一部分。布局变更必须显式进行，路由不能依赖进程随机种子。</summary>
public sealed class SonnetMqPartitionTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public void PublishedTopicsAreExactlyTheSubscribedLayout(int count)
    {
        var options = new SonnetMqEventBusOptions { DataPartitions = count };
        var topics = SonnetMqEventBusTopics.GetSubscriptions(options);
        Assert.Equal(6 + 2 * count, topics.Count);
        Assert.Equal(topics.Count, topics.Select(t => t.Topic).Distinct().Count());
        var devices = Enumerable.Range(0, 128).Select(i => new Guid(i + 1, 1, 1, new byte[8])).ToArray();
        foreach (var name in new[] { SonnetMqEventBusTopics.TelemetryData, SonnetMqEventBusTopics.AttributeData })
        {
            var expected = topics.Where(t => t.Kind == (name == SonnetMqEventBusTopics.TelemetryData
                    ? SonnetMqEventKinds.TelemetryData : SonnetMqEventKinds.AttributeData))
                .Select(t => t.Topic).Order().ToArray();
            var actual = devices.Select(id => SonnetMqEventBusTopics.Route(name, id, options)).Distinct().Order();
            Assert.Equal(expected, actual);
            if (count == 1)
                Assert.Equal(name, Assert.Single(expected));
            else
                Assert.DoesNotContain(name, expected);
        }
        Assert.Equal(SonnetMqEventBusTopics.Alarm,
            SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.Alarm, Guid.Empty, options));
        Assert.Single(topics, t => t.Kind == SonnetMqEventKinds.TelemetryRecovery);
    }

    [Fact]
    public void DeviceRouteIsStableAndMissingIdentityIsRejected()
    {
        var options = new SonnetMqEventBusOptions { DataPartitions = 8 };
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var name = SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.TelemetryData, id, options);
        Assert.Equal(SonnetMqEventBusTopics.TelemetryData + ".p08.04", name);
        Assert.Equal(name[^7..], SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.AttributeData, id, options)[^7..]);
        Assert.Throws<InvalidDataException>(() =>
            SonnetMqEventBusTopics.Route(SonnetMqEventBusTopics.TelemetryData, Guid.Empty, options));
        Assert.Throws<InvalidOperationException>(() =>
            SonnetMqEventBusTopics.GetSubscriptions(new SonnetMqEventBusOptions { DataPartitions = 3 }));
    }
}
