using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Controllers;
using IoTSharp.Data;
using IoTSharp.EventBus;
using IoTSharp.EventBus.SonnetMQ;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
    [InlineData("continuous", "Lag=1500000000")]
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
                    ProcessingDiagnosticsSeconds = mode is "off" or "continuous" ? 0 : 30,
                    ContinuousDiagnosticsHours = mode == "continuous" ? 1 : 0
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
            services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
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
            Assert.Equal(2L, metrics.PublishedTotal);
            Assert.Equal(1L, metrics.AcknowledgedTotal);
            Assert.Equal(1L, metrics.PendingTotal);
            var main = Assert.Single(metrics.Topics, topic => topic.Kind == "telemetry-data");
            Assert.Equal(1L, main.AcknowledgedTotal);
            Assert.Null(main.WindowSeconds);
            Assert.Null(main.OldestMessageAgeSeconds);
            var summary = metrics.WithoutTopics();
            Assert.Null(summary.Topics);
            Assert.Equal(1L, summary.PendingTotal);
            Assert.NotNull(metrics.Topics);

            // 共享缓存先被匿名访问，再由管理员查看，最后降回租户，不能泄漏或原地裁掉主题明细。
            var controller = new MetricsController(provider.GetRequiredService<ILogger<MetricsController>>(),
                provider.GetRequiredService<IPublisher>(), provider.GetRequiredService<IEasyCachingProviderFactory>(),
                Options.Create(new AppSettings { CachingUseIn = CachingUseIn.InMemory }))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var anonymous = await controller.EventBus().WaitAsync(token);
            Assert.Equal(2L, anonymous.Data.PublishedTotal);
            Assert.Null(anonymous.Data.Topics);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, nameof(UserRole.SystemAdmin))], "test"));
            var privileged = await controller.EventBus().WaitAsync(token);
            Assert.NotEmpty(privileged.Data.Topics);
            controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, nameof(UserRole.TenantAdmin))], "test"));
            Assert.Null((await controller.EventBus().WaitAsync(token)).Data.Topics);
            Assert.NotEmpty(privileged.Data.Topics);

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

    /// <summary>同设备的遥测与属性落在各自队列的同号分区，分区监控不重复累加旧布局。</summary>
    [Fact]
    public async Task PartitionedPublisher_MetricsMatchPhysicalTopics()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var directory = Directory.CreateTempSubdirectory("iotsharp-mq-partition-metrics-");
        try
        {
            using var client = new SndbMqClient($"Data Source={directory.FullName};Mode=Embedded");
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOptions();
            services.AddSingleton<SonnetMqActiveEventCoalescer>();
            using var provider = services.BuildServiceProvider();
            var options = new SonnetMqEventBusOptions { DataPartitions = 2 };
            var publisher = new SonnetMqPublisher(Options.Create(options), client,
                provider.GetRequiredService<SonnetMqActiveEventCoalescer>());
            var id = Guid.Parse("6905b4bc-7456-44f2-98e1-926e87e05e50");
            var suffix = FormattableString.Invariant($"p02.{SonnetMqEventBusTopics.Partition(id, 2):00}");
            var telemetry = $"{Telemetry}.{suffix}";
            var attributes = $"{Attributes}.{suffix}";
            Assert.Equal(0, await client.EnsureConsumerGroupAsync(telemetry, "iotsharp", token));
            Assert.Equal(0, await client.EnsureConsumerGroupAsync(attributes, "iotsharp", token));
            await client.PublishAsync(Telemetry, "legacy"u8.ToArray(), cancellationToken: token);
            await publisher.PublishTelemetryData(new PlayloadData
            {
                DeviceId = id, DataCatalog = DataCatalog.TelemetryData, MsgBody = new() { ["sample"] = 42 }
            }).WaitAsync(token);
            await publisher.PublishAttributeData(new PlayloadData
            {
                DeviceId = id, DataCatalog = DataCatalog.AttributeData, MsgBody = new() { ["mode"] = "test" }
            }).WaitAsync(token);
            var snapshot = await publisher.GetMetrics().WaitAsync(token);
            Assert.Equal(2L, snapshot.PublishedTotal);
            Assert.Equal(2L, snapshot.PendingTotal);
            Assert.Equal(1L, Assert.Single(snapshot.Topics, s => s.Kind == "telemetry-data" && s.Partition == suffix).PendingTotal);
            Assert.Equal(1L, Assert.Single(snapshot.Topics, s => s.Kind == "attribute-data" && s.Partition == suffix).PendingTotal);
            Assert.Equal(1L, (await client.GetStatsAsync(Telemetry, token)).NextOffset);
        }
        finally
        {
            directory.Refresh();
            if (directory.Exists && directory.LinkTarget is null && directory.Parent?.FullName == parent
                && directory.Name.StartsWith("iotsharp-mq-partition-metrics-", StringComparison.Ordinal))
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
            Assert.Equal(large ? 6_000_000_000L : 209L, metrics.PublishedTotal);
            var main = Assert.Single(metrics.Topics, topic => topic.Kind == "telemetry-data");
            Assert.Equal(large ? 3_000_000_000L : 100L, main.PublishedTotal);
            if (large)
            {
                Assert.Equal(3_000_000_000L, metrics.AcknowledgedTotal);
                Assert.Equal(3_000_000_000L, metrics.PendingTotal);
                Assert.Equal(1_500_000_000L, main.PendingTotal);
            }
            else
            {
                // 旧契约对欠保留位点只统计仍可消费的部分，新契约明确标记无法核实。
                Assert.Null(metrics.AcknowledgedTotal);
                Assert.Null(metrics.PendingTotal);
                Assert.Null(main.PendingTotal);
                Assert.Null(Assert.Single(metrics.Topics, topic => topic.Kind == "attribute-data").AcknowledgedTotal);
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await broker.StopAsync(shutdown.Token);
        }
    }
}
