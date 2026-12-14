using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.EventBus;
using IoTSharp.EventBus.SonnetMQ;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Data.Mq;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证消费组隔离、保留窗口和统计接口的整数边界。</summary>
public sealed class SonnetMqMetricsTests
{
    private const string Telemetry = "iotsharp.services.datastream.telemetrydata";
    private const string Attributes = "iotsharp.services.datastream.attributedata";

    /// <summary>嵌入式队列中观察组已追平时，仪表盘仍显示业务组未确认的消息。</summary>
    [Fact]
    public async Task GetMetrics_ObserverCaughtUp_UsesConfiguredConsumerGroup()
    {
        const string group = "site-consumer";
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var directory = Directory.CreateDirectory(Path.Combine(parent, "iotsharp-mq-metrics-" + Guid.NewGuid().ToString("N")));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            using var client = new SndbMqClient($"Data Source={directory.FullName};Mode=Embedded");
            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<SonnetMqEventBusOptions>(options => options.ConsumerGroup = group);
            services.AddSingleton(client);
            services.AddSingleton<SonnetMqActiveEventCoalescer>();
            services.AddTransient<IPublisher, SonnetMqPublisher>();
            using var provider = services.BuildServiceProvider();
            var first = await client.PublishAsync(Telemetry, "a"u8.ToArray(), cancellationToken: token);
            var second = await client.PublishAsync(Telemetry, "b"u8.ToArray(), cancellationToken: token);
            await client.PullAsync(Telemetry, group, 2, token);
            await client.PullAsync(Telemetry, "iotsharp", 2, token);
            await client.AckAsync(Telemetry, group, first, token);
            await client.AckAsync(Telemetry, "iotsharp", second, token);

            var metrics = await provider.GetRequiredService<IPublisher>().GetMetrics().WaitAsync(token);
            Assert.Equal(2, metrics.PublishedSucceeded);
            Assert.Equal(1, metrics.ReceivedSucceeded);
            Assert.Equal(1, metrics.PendingMessages);
            Assert.Equal(2, metrics.Subscribers);

            var legacy = new SonnetMqPublisher(client, provider.GetRequiredService<SonnetMqActiveEventCoalescer>(), null);
            var defaults = await legacy.GetMetrics().WaitAsync(token);
            Assert.Equal(2, defaults.ReceivedSucceeded);
            Assert.Equal(0, defaults.PendingMessages);
        }
        finally
        {
            if (directory.Parent?.FullName == parent && Directory.Exists(directory.FullName))
                directory.Delete(recursive: true);
        }
    }

    /// <summary>通过本地统计快照模拟已裁剪的主题及超出 Int32 的累计量，避免实际生成大量消息。</summary>
    [Theory]
    [InlineData(false, 209, 3, 8)]
    [InlineData(true, int.MaxValue, int.MaxValue, int.MaxValue)]
    public async Task GetMetrics_RetainedRangeAndLargeTotals_CountsOnlyAvailableMessages(
        bool large, int published, int received, int pending)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var broker = builder.Build();
        broker.MapPost("/v1/db/events/mq/{topic}/stats", (string topic) =>
        {
            var consumerOffsets = new Dictionary<string, long>();
            long messageCount = 0, nextOffset = 0;
            if (topic is Telemetry or Attributes)
            {
                nextOffset = large ? 3_000_000_000L : topic == Telemetry ? 100 : 109;
                messageCount = large ? 2_000_000_000L : topic == Telemetry ? 5 : 3;
                consumerOffsets["observer"] = nextOffset;
                if (large || topic == Telemetry)
                    consumerOffsets["iotsharp"] = large ? 1_500_000_000L : 3;
            }
            return Results.Json(new { topic, messageCount, nextOffset, consumerOffsets });
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await broker.StartAsync(timeout.Token);
        try
        {
            using var client = new SndbMqClient($"Data Source=sonnetdb+{broker.Urls.Single()}/events;Protocol=Rest;Timeout=2");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOptions();
            services.AddSingleton<SonnetMqActiveEventCoalescer>();
            using var provider = services.BuildServiceProvider();
            var publisher = new SonnetMqPublisher(client, provider.GetRequiredService<SonnetMqActiveEventCoalescer>());
            var metrics = await publisher.GetMetrics().WaitAsync(timeout.Token);
            Assert.Equal(published, metrics.PublishedSucceeded);
            Assert.Equal(received, metrics.ReceivedSucceeded);
            Assert.Equal(pending, metrics.PendingMessages);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await broker.StopAsync(shutdown.Token);
        }
    }
}
