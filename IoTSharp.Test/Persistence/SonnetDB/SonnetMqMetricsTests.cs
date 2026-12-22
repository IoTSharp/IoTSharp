using System;
using System.Collections.Concurrent;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.Data.Mq;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证消费组隔离、保留窗口和统计接口的整数边界。</summary>
public sealed class SonnetMqMetricsTests
{
    private const string Telemetry = "iotsharp.services.datastream.telemetrydata";
    private const string Attributes = "iotsharp.services.datastream.attributedata";

    /// <summary>暂停消费时仍可读启动诊断。核对大位点、缺组和越界，禁止诊断触发拉取或确认。</summary>
    [Theory]
    [InlineData("valid", "Lag=1500000000")]
    [InlineData("missing", "Consumer=UNKNOWN Retained=2000000000 Lag=UNKNOWN")]
    [InlineData("trimmed", "Lag=UNKNOWN")]
    [InlineData("future", "Lag=UNKNOWN")]
    [InlineData("error", "Next=UNKNOWN Consumer=UNKNOWN Retained=UNKNOWN Lag=UNKNOWN")]
    [InlineData("off", "")]
    public async Task ProcessingDiagnostics_SamplesPausedQueuesWithoutDispatch(string mode, string expected)
    {
        const string group = "private-group";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var broker = builder.Build();
        var reads = new ConcurrentQueue<string>();
        var otherWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broker.MapPost("/v1/db/events/mq/{topic}/{command}", (string topic, string command) =>
        {
            if (topic.StartsWith(Telemetry, StringComparison.Ordinal))
                reads.Enqueue(command);
            if (command == "pull")
            {
                if (topic == Attributes)
                    otherWorker.TrySetResult();
                return Results.Json(new { messages = Array.Empty<object>() });
            }
            if (topic == Telemetry && mode == "error")
                return Results.Text("sensitive-error", statusCode: 503);
            long nextOffset = 3_000_000_000L;
            var consumerOffsets = new Dictionary<string, long> { ["observer"] = nextOffset };
            // 异常位点只属于已暂停的遥测主题。属性组仍在正常运行，必须具有可拉取的有效位点。
            if (topic == Attributes)
                consumerOffsets[group] = 1_500_000_000L;
            else if (mode != "missing")
                consumerOffsets[group] = mode switch
                {
                    "trimmed" => 1, "future" => nextOffset + 1, _ => 1_500_000_000L
                };
            return Results.Json(new { topic, messageCount = 2_000_000_000L, nextOffset, consumerOffsets });
        });
        await broker.StartAsync(token);
        try
        {
            using var client = new SndbMqClient($"Data Source=sonnetdb+{broker.Urls.Single()}/events;Protocol=Rest;Timeout=2");
            using var services = new ServiceCollection().BuildServiceProvider();
            var log = new QueueLogger();
            using var worker = new SonnetMqEventBusWorker(client, services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new SonnetMqEventBusOptions
                {
                    ConsumerGroup = group, PauseTelemetryConsumption = true,
                    ProcessingDiagnosticsSeconds = mode == "off" ? 0 : 30
                }), log);
            await worker.StartAsync(token);
            try
            {
                await otherWorker.Task.WaitAsync(token);
                if (mode == "off")
                {
                    Assert.Empty(reads);
                    Assert.Empty(log.Lines);
                    return;
                }
                await log.Complete.Task.WaitAsync(token);
                Assert.Equal(new[] { "stats", "stats" }, reads.ToArray());
                var main = Assert.Single(log.Lines, s => s.Contains("queue telemetry-data AtUtc="));
                Assert.Contains(expected, main);
                Assert.Contains(log.Lines, s => s.Contains("queue attribute-data AtUtc="));
                Assert.Contains(log.Lines, s => s.Contains("queue telemetry-recovery AtUtc="));
                Assert.All(log.Lines, s =>
                {
                    Assert.DoesNotContain(group, s);
                    Assert.DoesNotContain("sensitive-error", s);
                });
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await worker.StopAsync(stop.Token);
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await broker.StopAsync(shutdown.Token);
        }
    }

    private sealed class QueueLogger : ILogger<SonnetMqEventBusWorker>
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public readonly TaskCompletionSource Complete = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            var line = formatter(state, exception);
            if (!line.StartsWith("SonnetMQ queue ", StringComparison.Ordinal))
                return;
            Lines.Enqueue(line);
            if (Lines.Count == 3)
                Complete.TrySetResult();
        }
    }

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
