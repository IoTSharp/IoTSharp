#nullable enable

using IoTSharp.Test;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.EventBus;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Data;
using SonnetDB.Data.Mq;
using SonnetDB.Data.ObjectStorage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>集中验证 SonnetDbComponentInitializationTests 相关的测试行为。</summary>
public sealed partial class SonnetDbComponentInitializationTests : IDisposable
{
    private readonly string _root;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    /// <summary>验证 SonnetDbComponentInitializationTests 对应的测试场景。</summary>
    public SonnetDbComponentInitializationTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(Path.GetTempPath(), "iotsharp-sonnetdb-components-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    public void Dispose()
    {
        TryDeleteDirectory(_root);
    }

    /// <summary>验证 SonnetDBStorage_WhenConstructed_PreparesTelemetryDatabase 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetDBStorage_WhenConstructed_PreparesTelemetryDatabase()
    {
        var telemetryPath = Path.Combine(_root, "telemetry");
        var settings = new AppSettings
        {
            ConnectionStrings = new Dictionary<string, string>
            {
                ["TelemetryStorage"] = $"Data Source={telemetryPath};Measurement=TelemetryData;AutoCreate=true"
            }
        };

        var storage = new SonnetDBStorage(
            NullLogger<SonnetDBStorage>.Instance,
            Options.Create(settings));

        Assert.True(Directory.Exists(telemetryPath));
        Assert.True(await storage.CheckTelemetryStorage());
    }

    /// <summary>验证 UseSonnetMQ_WhenRegistered_PreparesEventDatabase 对应的测试场景。</summary>
    [Fact]
    public async Task UseSonnetMQ_WhenRegistered_PreparesEventDatabase()
    {
        var services = new ServiceCollection();
        var healthChecks = services.AddHealthChecks();
        var eventPath = Path.Combine(_root, "events");

        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ,
                EventBusMQ = EventBusMQ.SonnetMQ,
                ConsumerThreadCount = 1
            };
            options.EventBusStore = string.Empty;
            options.EventBusMQ = $"Data Source={eventPath}";
            options.HealthChecks = healthChecks;
            options.UseSonnetMQ();
        });

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<SndbMqClient>();
        var stats = await client.GetStatsAsync("iotsharp.startup.probe");

        Assert.True(Directory.Exists(eventPath));
        Assert.Equal("iotsharp.startup.probe", stats.Topic);
    }

    /// <summary>验证 SonnetMQ_InvalidTelemetry_RetriesBeforeAcknowledgingDeadLetter 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_InvalidTelemetry_RetriesBeforeAcknowledgingDeadLetter()
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        var storage = new FailingTelemetryStorage();
        services.AddSingleton<IStorage>(storage);
        var healthChecks = services.AddHealthChecks();
        var ruleCalls = 0;
        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ,
                EventBusMQ = EventBusMQ.SonnetMQ,
                ConsumerThreadCount = 1
            };
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "events")}";
            options.HealthChecks = healthChecks;
            options.RunRules = (_, _, _) =>
            {
                Interlocked.Increment(ref ruleCalls);
                return Task.CompletedTask;
            };
            options.UseSonnetMQ();
        });

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            await client.PublishAsync(topic, "{"u8.ToArray(), cancellationToken: timeout.Token);

            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            for (var attempt = 0; attempt < 80; attempt++)
            {
                var pending = await client.GetStatsAsync(topic, timeout.Token);
                var deadLetters = await client.GetStatsAsync(topic + ".errors", timeout.Token);
                // 根据当前测试条件选择对应的验证路径。
                if (deadLetters.NextOffset == 1 && pending.ConsumerOffsets.GetValueOrDefault("iotsharp") == 1)
                {
                    Assert.Equal(0, storage.Attempts);
                    Assert.Equal(0, Volatile.Read(ref ruleCalls));
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }

            Assert.Fail("Telemetry was not retried and moved to the dead-letter topic.");
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>用真实嵌入式队列和时序库验证混合设备批次中，只有冲突消息被队列转入死信。</summary>
    [Theory]
    [InlineData(3, 1)]
    [InlineData(3, 1, true)]
    [InlineData(640, 0)]
    [InlineData(640, 163)]
    [InlineData(640, 639)]
    public async Task SonnetMQ_FieldConflict_ConfirmsOnlyProcessedPrefix(int size, int badIndex, bool failRecoveryRule = false)
    {
        using var observations = ObserveDeliveries(out var counts);
        const string source = "iotsharp.services.datastream.telemetrydata";
        var topic = failRecoveryRule ? source + ".recovery" : source;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        var settings = new AppSettings
        {
            EventBus = EventBusFramework.SonnetMQ,
            EventBusMQ = EventBusMQ.SonnetMQ,
            ConsumerThreadCount = 10,
            ConnectionStrings = new Dictionary<string, string>
            {
                ["TelemetryStorage"] = $"Data Source={Path.Combine(_root, "series")};AutoCreate=true"
            }
        };
        var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        services.AddSingleton<IStorage>(storage);
        var health = services.AddHealthChecks();
        var rules = new ConcurrentQueue<(Guid Device, EventType Kind)>();
        var ruleFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.AddEventBus(options =>
        {
            options.AppSettings = settings;
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "events")}";
            options.HealthChecks = health;
            options.RunRules = (id, _, kind) =>
            {
                rules.Enqueue((id, kind));
                if (failRecoveryRule && kind == EventType.TelemetryArray)
                {
                    ruleFailed.TrySetResult();
                    throw new InvalidOperationException("Rule failed after a side effect.");
                }
                return Task.CompletedTask;
            };
            options.UseSonnetMQ();
        });

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var start = new DateTime(2026, 12, 9, 11, 59, 47, DateTimeKind.Utc);
        var devices = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        PlayloadData Payload(int index) => new()
        {
            DeviceId = devices[(index + devices.Length) % devices.Length],
            DataCatalog = DataCatalog.TelemetryData,
            DataSide = DataSide.ClientSide,
            ts = start.AddMilliseconds(index),
            MsgBody = new Dictionary<string, object> { ["readerStatus"] = index == badIndex ? "offline" : 1.5 }
        };
        // 原列和后缀列都已是数值，字符串不能覆盖任一列，仍需精确隔离。
        var seed = Payload(badIndex % devices.Length - devices.Length);
        seed.MsgBody["readerStatus_string"] = 1.5;
        Assert.True((await storage.StoreTelemetryAsync(seed)).result);
        byte[]? badPayload = null;
        for (var index = 0; index < size; index++)
        {
            var payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(Payload(index)));
            if (index == badIndex)
                badPayload = payload;
            var headers = new Dictionary<string, string>();
            if (failRecoveryRule)
            {
                headers["x-original-topic"] = source;
                headers["x-original-offset"] = (100 + index).ToString();
            }
            await client.PublishAsync(topic, payload, headers, timeout.Token);
        }

        await worker.StartAsync(timeout.Token);
        try
        {
            if (failRecoveryRule)
            {
                await ruleFailed.Task.WaitAsync(timeout.Token);
                // 覆盖恢复主题原有的首次重投等待时间，不能重复第一条规则的副作用。
                await Task.Delay(1500, timeout.Token);
                Assert.Equal(2, rules.Count);
                Assert.Empty(counts);
                Assert.Equal(0, (await client.GetStatsAsync(topic, timeout.Token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
                Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", timeout.Token)).NextOffset);
                return;
            }
            for (var attempt = 0; attempt < 300; attempt++)
            {
                var stats = await client.GetStatsAsync(topic, timeout.Token);
                if (stats.ConsumerOffsets.GetValueOrDefault("iotsharp") == size
                    && counts.GetValueOrDefault("completed") == size - 1 && counts.GetValueOrDefault("dead_lettered") == 1
                    && counts.GetValueOrDefault("isolated.type_mismatch") == 1)
                    break;
                await Task.Delay(100, timeout.Token);
            }
            Assert.Equal(size, (await client.GetStatsAsync(topic, timeout.Token)).ConsumerOffsets["iotsharp"]);
            var dead = Assert.Single(await client.PullAsync(topic + ".dlq", "check", 2, timeout.Token));
            Assert.Equal(size - 1, counts["completed"]);
            Assert.Equal(1, counts["dead_lettered"]);
            Assert.Equal(1, counts["isolated.type_mismatch"]);
            Assert.True(counts["retry"] > 0);
            Assert.Equal(badIndex.ToString(), dead.Headers["x-original-offset"]);
            Assert.Equal(badPayload, dead.Payload);
            Assert.Contains("readerStatus", dead.Headers["x-dead-letter-reason"]);
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".errors", timeout.Token)).NextOffset);
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".recovery", timeout.Token)).NextOffset);
            var expected = Enumerable.Range(0, size).Where(i => i != badIndex).ToArray();
            Assert.Equal(expected.SelectMany(i => new[] { (devices[i % 3], EventType.Telemetry),
                (devices[i % 3], EventType.TelemetryArray) }), rules.ToArray());
            foreach (var device in devices)
            {
                var history = await storage.LoadTelemetryAsync(device, "readerStatus", start,
                    start.AddMilliseconds(size), TimeSpan.Zero, Aggregate.None);
                Assert.Equal(expected.Where(i => devices[i % 3] == device).Select(i => start.AddMilliseconds(i)),
                    history.Select(point => point.DateTime));
            }
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>验证 SonnetMQ_WriteRecoveryRequired_RetriesAtSameOffsetWithoutDeadLetter 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_WriteRecoveryRequired_RetriesAtSameOffsetWithoutDeadLetter()
    {
        var storage = new GuardedTelemetryStorage();
        await VerifyGuardedTelemetryAsync(storage, expectRecovery: true);
    }

    /// <summary>验证 SonnetMQ_UnconfirmedBatchResult_HaltsWithoutSingleWritesOrDeadLetter 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_UnconfirmedBatchResult_HaltsWithoutSingleWritesOrDeadLetter()
    {
        var storage = new GuardedTelemetryStorage(unconfirmedBatch: true);
        await VerifyGuardedTelemetryAsync(storage, expectRecovery: false);
    }

    /// <summary>验证 SonnetMQ_PartialWriteRecovery_RetriesWithIngestionReconciliation 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_PartialWriteRecovery_RetriesWithIngestionReconciliation()
    {
        var storage = new GuardedTelemetryStorage(partial: true);
        await VerifyGuardedTelemetryAsync(storage, expectRecovery: true, expectRecoveryParking: true);
    }

    /// <summary>验证 SonnetMQ_WriteRecoveryFromRules_HaltsAfterSuccessfulStorage 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_WriteRecoveryFromRules_HaltsAfterSuccessfulStorage()
    {
        var storage = new GuardedTelemetryStorage();
        await VerifyGuardedTelemetryAsync(storage, expectRecovery: false, guardFromRules: true);
    }

    /// <summary>验证 VerifyGuardedTelemetryAsync 对应的测试条件和结果。</summary>
    private async Task VerifyGuardedTelemetryAsync(
        GuardedTelemetryStorage storage,
        bool expectRecovery,
        bool guardFromRules = false,
        bool expectRecoveryParking = false)
    {
        using var observations = ObserveDeliveries(out var counts);
        const string topic = "iotsharp.services.datastream.telemetrydata";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IStorage>(storage);
        var healthChecks = services.AddHealthChecks();
        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ,
                EventBusMQ = EventBusMQ.SonnetMQ,
                ConsumerThreadCount = 1
            };
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "guarded-events")}";
            options.HealthChecks = healthChecks;
            // 根据当前测试条件选择对应的验证路径。
            if (guardFromRules)
            {
                storage.AllowWrites();
                options.RunRules = (_, _, _) => storage.Reject();
            }
            options.UseSonnetMQ();
        });

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await worker.StartAsync(timeout.Token);
        try
        {
            await provider.GetRequiredService<IPublisher>().PublishTelemetryData(new PlayloadData
            {
                DeviceId = Guid.NewGuid(),
                DataCatalog = DataCatalog.TelemetryData,
                DataSide = DataSide.ClientSide,
                MsgBody = new Dictionary<string, object> { ["temperature"] = 22.5 }
            });
            await storage.FirstGuard.Task.WaitAsync(timeout.Token);
            // 根据当前测试条件选择对应的验证路径。
            if (expectRecovery)
            {
                // 超过原三次死信阈值，确认恢复等待独立于数据错误的重试计数。
                await storage.ThirdGuard.Task.WaitAsync(timeout.Token);
            }
            // 前置条件未满足时，验证兼容处理分支。
            else
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1250), timeout.Token);
                Assert.Equal(1, storage.GuardAttempts);
                Assert.Equal(guardFromRules ? 1 : 0, storage.SuccessfulWrites);
            }

            var sourceStats = await client.GetStatsAsync(topic, timeout.Token);
            var recoveryStats = await client.GetStatsAsync(topic + ".recovery", timeout.Token);
            Assert.Equal(expectRecoveryParking ? 1 : 0, sourceStats.ConsumerOffsets.GetValueOrDefault("iotsharp"));
            Assert.Equal(0, recoveryStats.ConsumerOffsets.GetValueOrDefault("iotsharp"));
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".errors", timeout.Token)).NextOffset);
            Assert.Equal(0, storage.IndividualWrites);
            Assert.Equal(expectRecoveryParking ? 1 : 0, counts.GetValueOrDefault("parked"));
            Assert.Equal(0, counts.GetValueOrDefault("completed"));

            // 根据当前测试条件选择对应的验证路径。
            if (!expectRecovery)
            {
                var report = await provider.GetRequiredService<HealthCheckService>()
                    .CheckHealthAsync(check => check.Tags.Contains("ready"), timeout.Token);
                Assert.Equal(HealthStatus.Unhealthy, report.Status);
                Assert.Contains("telemetry-data", report.Entries["SonnetMQ subscriptions"].Description);
                return;
            }

            storage.AllowWrites();
            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            for (var attempt = 0; attempt < 80; attempt++)
            {
                var stats = await client.GetStatsAsync(expectRecoveryParking ? topic + ".recovery" : topic, timeout.Token);
                // 根据当前测试条件选择对应的验证路径。
                if (stats.ConsumerOffsets.GetValueOrDefault("iotsharp") == 1 && counts.GetValueOrDefault("completed") == 1)
                {
                    Assert.Equal(1, storage.SuccessfulWrites);
                    Assert.Equal(0, (await client.GetStatsAsync(topic + ".errors", timeout.Token)).NextOffset);
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }
            Assert.Fail("Telemetry failed to resume from its held position.");
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>集中验证 GuardedTelemetryStorage 相关的测试行为。</summary>
    private sealed class GuardedTelemetryStorage(bool unconfirmedBatch = false, bool partial = false)
        : EFStorage(NullLogger<EFStorage>.Instance, null!, Options.Create(new AppSettings()))
    {
        private int _guards;
        private int _individualWrites;
        private int _successfulWrites;
        private int _allowWrites;

        internal TaskCompletionSource FirstGuard { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ThirdGuard { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int GuardAttempts => Volatile.Read(ref _guards);
        internal int IndividualWrites => Volatile.Read(ref _individualWrites);
        internal int SuccessfulWrites => Volatile.Read(ref _successfulWrites);

        /// <summary>验证 Write 对应的测试场景。</summary>
        internal void AllowWrites() => Volatile.Write(ref _allowWrites, 1);

        /// <summary>验证 StoreTelemetryAsync 对应的测试场景。</summary>
        public override Task<(bool result, List<TelemetryData> telemetries)> StoreTelemetryAsync(PlayloadData msg)
        {
            Interlocked.Increment(ref _individualWrites);
            Store();
            return Task.FromResult<(bool, List<TelemetryData>)>((true, []));
        }

        /// <summary>验证 StoreTelemetryBatchAsync 对应的测试场景。</summary>
        public override Task<TelemetryBatchStoreResult> StoreTelemetryBatchAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (unconfirmedBatch)
            {
                Interlocked.Increment(ref _guards);
                FirstGuard.TrySetResult();
                return Task.FromResult(new TelemetryBatchStoreResult(false, [], messages.Count));
            }

            Store();
            return Task.FromResult(new TelemetryBatchStoreResult(true, [], messages.Count));
        }

        /// <summary>验证 Reject 对应的测试场景。</summary>
        internal Task Reject()
        {
            int attempts = Interlocked.Increment(ref _guards);
            FirstGuard.TrySetResult();
            // 根据当前测试条件选择对应的验证路径。
            if (attempts == 3)
                ThirdGuard.TrySetResult();

            throw new SndbServerException(partial ? SonnetDbWriteRecovery.Partial : SonnetDbWriteRecovery.Required,
                "Synthetic write recovery guard.", partial ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
        }

        /// <summary>验证 Store 对应的测试场景。</summary>
        private void Store()
        {
            // 根据当前测试条件选择对应的验证路径。
            if (Volatile.Read(ref _allowWrites) != 0)
            {
                Interlocked.Increment(ref _successfulWrites);
                return;
            }

            Reject();
        }
    }

    /// <summary>集中验证 FailingTelemetryStorage 相关的测试行为。</summary>
    private sealed class FailingTelemetryStorage()
        : EFStorage(NullLogger<EFStorage>.Instance, null!, Options.Create(new AppSettings()))
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        /// <summary>验证 StoreTelemetryAsync 对应的测试场景。</summary>
        public override Task<(bool result, List<TelemetryData> telemetries)> StoreTelemetryAsync(PlayloadData msg)
        {
            Interlocked.Increment(ref _attempts);
            return Task.FromResult<(bool, List<TelemetryData>)>((false, []));
        }

        /// <summary>验证 StoreTelemetryBatchAsync 对应的测试场景。</summary>
        public override Task<TelemetryBatchStoreResult> StoreTelemetryBatchAsync(IReadOnlyCollection<PlayloadData> messages)
            => Task.FromResult(new TelemetryBatchStoreResult(false, [], messages.Count));
    }

    /// <summary>ACK 丢包先读原消费组。已提交不重发，位点变化或消费组消失时停订阅，不重复写入和执行规则。</summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(true, false, false, false, false, "partial")]
    [InlineData(true, false, false, false, false, "ahead")]
    [InlineData(true, false, false, false, false, "missing")]
    [InlineData(true, true, false, false, false, "read-timeout")]
    [InlineData(false, false, false, false, false, "trimmed-before-start")]
    public async Task SonnetMQ_ConfirmsCompletedTelemetryWithoutReplayingWritesOrSkippingAnOffset(
        bool failFirstAck, bool commitBeforeLostResponse, bool offsetGap, bool stopDuringRules = false, bool abort = false,
        string? readback = null)
    {
        using var observations = ObserveDeliveries(out var counts);
        const string topic = "iotsharp.services.datastream.telemetrydata";
        var timestamp = DateTimeOffset.UtcNow;
        var payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(new PlayloadData
        {
            DeviceId = Guid.NewGuid(),
            DataCatalog = DataCatalog.TelemetryData,
            DataSide = DataSide.ClientSide,
            MsgBody = new Dictionary<string, object> { ["temperature"] = 22.5 }
        }));
        var messages = new long[] { 10, 11, 12 }.Select(offset => new
        {
            topic,
            offset,
            timestampUtc = timestamp,
            headers = new Dictionary<string, string>(),
            payload
        }).ToArray();
        var storage = new RecordingTelemetryStorage();
        var ruleCalls = 0;
        var releaseRules = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedRules = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pullsBeforeAck = 0;
        var totalPulls = 0;
        var serverNextOffset = offsetGap || readback == "trimmed-before-start" ? 9L : 10L;
        var firstPull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgements = new ConcurrentQueue<(long Offset, int BatchWrites, int RuleCalls)>();
        var acknowledgementCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int readbacks = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var broker = builder.Build();
        broker.MapPost("/v1/db/events/mq/{topic}/stats", (string topic) =>
        {
            bool main = topic == messages[0].topic;
            bool checking = main && !acknowledgements.IsEmpty;
            if (checking && Interlocked.Increment(ref readbacks) == 1 && readback == "read-timeout")
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            long next = Volatile.Read(ref serverNextOffset);
            if (checking && next == messages[^1].offset + 1)
                acknowledgementCompleted.TrySetResult();
            return Results.Json(new
            {
                topic,
                // 位点 9 已裁剪与服务端声称保留位点 9 却只返回 10 起的数据需分别验证。
                messageCount = main ? messages.Length + (offsetGap ? 1 : 0) : 0,
                nextOffset = main ? Math.Max(next, messages[^1].offset + 1) : 0,
                consumerOffsets = main && !(checking && readback == "missing")
                    ? new Dictionary<string, long> { ["iotsharp"] = next }
                    : new Dictionary<string, long>()
            });
        });
        broker.MapPost("/v1/db/events/mq/{topic}/pull", (string topic) =>
        {
            if (topic == messages[0].topic)
                Interlocked.Increment(ref totalPulls);
            if (topic == messages[0].topic && !acknowledgementCompleted.Task.IsCompleted)
            {
                Interlocked.Increment(ref pullsBeforeAck);
                firstPull.TrySetResult();
            }
            return Results.Json(new
            {
                messages = topic == messages[0].topic
                    ? messages.Where(message => message.offset >= Volatile.Read(ref serverNextOffset)).ToArray()
                    : []
            });
        });
        broker.MapPost($"/v1/db/events/mq/{topic}/ack", async (HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync<JsonElement>(context.RequestAborted);
            var offset = request.GetProperty("offset").GetInt64();
            acknowledgements.Enqueue((offset, storage.BatchWrites, Volatile.Read(ref ruleCalls)));
            // 根据当前测试条件选择对应的验证路径。
            if (failFirstAck && acknowledgements.Count == 1)
            {
                if (commitBeforeLostResponse)
                    Volatile.Write(ref serverNextOffset, offset + 1);
                else if (readback == "partial")
                    Volatile.Write(ref serverNextOffset, offset - 1);
                else if (readback == "ahead")
                    Volatile.Write(ref serverNextOffset, offset + 2);
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            Volatile.Write(ref serverNextOffset, offset + 1);
            // 根据当前测试条件选择对应的验证路径。
            if (offset == messages[^1].offset)
            {
                acknowledgementCompleted.TrySetResult();
            }
            return Results.Json(new { topic, consumerGroup = "iotsharp", nextOffset = offset + 1 });
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await broker.StartAsync(timeout.Token);
        using var client = new SndbMqClient($"Data Source=sonnetdb+{broker.Urls.Single()}/events;Protocol=Rest;Timeout=2");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IStorage>(storage);
        var healthChecks = services.AddHealthChecks();
        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ,
                EventBusMQ = EventBusMQ.SonnetMQ,
                ConsumerThreadCount = 1
            };
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "events")}";
            options.HealthChecks = healthChecks;
            options.RunRules = async (_, _, _) =>
            {
                startedRules.TrySetResult();
                await releaseRules.Task.WaitAsync(SonnetDbWriteRecovery.DispatchToken);
                Interlocked.Increment(ref ruleCalls);
            };
            options.RunRules += (_, _, _) =>
            {
                Assert.True(releaseRules.Task.IsCompleted, "The first rule delegate must finish before the second.");
                Interlocked.Increment(ref ruleCalls);
                return Task.CompletedTask;
            };
            options.UseSonnetMQ();
        });
        services.AddSingleton(client);

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        await worker.StartAsync(timeout.Token);
        try
        {
            if (readback == "trimmed-before-start")
            {
                await AssertMainSubscriptionHaltedAsync(provider.GetRequiredService<HealthCheckService>(), timeout.Token);
                Assert.Equal(0, Volatile.Read(ref totalPulls));
                Assert.Equal(0, storage.BatchWrites);
                Assert.Equal(0, Volatile.Read(ref ruleCalls));
                Assert.Empty(acknowledgements);
                return;
            }
            if (offsetGap)
            {
                await firstPull.Task.WaitAsync(timeout.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(300), timeout.Token);
                Assert.Equal(1, Volatile.Read(ref pullsBeforeAck));
                Assert.Equal(0, storage.BatchWrites);
                Assert.Equal(0, Volatile.Read(ref ruleCalls));
                Assert.Empty(acknowledgements);
                return;
            }

            await startedRules.Task.WaitAsync(timeout.Token);
            Assert.Empty(acknowledgements);
            Assert.Equal(0, Volatile.Read(ref ruleCalls));
            using var hostDeadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var stopping = stopDuringRules ? worker.StopAsync(hostDeadline.Token) : null;
            if (abort)
            {
                hostDeadline.Cancel();
                await stopping!.WaitAsync(timeout.Token);
                await worker.ExecuteTask!.WaitAsync(timeout.Token);
                Assert.Equal(1, Volatile.Read(ref totalPulls));
                Assert.Equal(1, storage.BatchWrites);
                Assert.Equal(0, Volatile.Read(ref ruleCalls));
                Assert.Empty(acknowledgements);
                Assert.Equal(10L, Volatile.Read(ref serverNextOffset));
                Assert.Empty(counts);
                return;
            }
            releaseRules.TrySetResult();
            if (readback is "partial" or "ahead" or "missing")
            {
                await AssertMainSubscriptionHaltedAsync(provider.GetRequiredService<HealthCheckService>(), timeout.Token);
                Assert.Equal((12L, 1, 12), Assert.Single(acknowledgements));
                Assert.Equal(1, Volatile.Read(ref readbacks));
                Assert.Equal(1, Volatile.Read(ref totalPulls));
                Assert.Empty(counts);
                return;
            }
            await acknowledgementCompleted.Task.WaitAsync(timeout.Token);
            if (stopping != null)
            {
                await stopping.WaitAsync(timeout.Token);
                Assert.Equal(1, Volatile.Read(ref totalPulls));
            }
            // 模拟服务端先提交位点再回包。等待消费者收到成功结果后再取消工作线程。
            for (int attempt = 0; attempt < 50 && counts.GetValueOrDefault("completed") == 0; attempt++)
                await Task.Delay(20, timeout.Token);
            Assert.Equal(0, storage.IndividualWrites);
            Assert.Equal(1, Volatile.Read(ref pullsBeforeAck));
            Assert.Equal(failFirstAck && !commitBeforeLostResponse
                ? [(12L, 1, 12), (12L, 1, 12)] : new[] { (12L, 1, 12) }, acknowledgements.ToArray());
            Assert.Equal(readback == "read-timeout" ? 2 : failFirstAck ? 1 : 0, Volatile.Read(ref readbacks));
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            releaseRules.TrySetResult();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
            await broker.StopAsync(shutdown.Token);
        }
        Assert.Equal(3, counts.GetValueOrDefault("completed"));
    }

    /// <summary>等待主遥测订阅明确停止。恢复订阅先停止时，不能提前结束检查。</summary>
    private static async Task AssertMainSubscriptionHaltedAsync(HealthCheckService health, CancellationToken token)
    {
        var report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
        for (int attempt = 0; attempt < 100 &&
            report.Entries["SonnetMQ subscriptions"].Description?.Contains("telemetry-data") != true; attempt++)
        {
            await Task.Delay(50, token);
            report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
        }
        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.Contains("telemetry-data", report.Entries["SonnetMQ subscriptions"].Description);
    }

    /// <summary>已有浮点列接收整数后，仅无损且相同的值可以通过对账。</summary>
    [Fact]
    public async Task AuditedRestart_MatchesOnlyLosslessIntegersInDoubleColumns()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var settings = new AppSettings
        {
            ConnectionStrings = new() { ["TelemetryStorage"] = $"Data Source={Path.Combine(_root, "numeric-restart")}" }
        };
        var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        var message = new PlayloadData
        {
            DeviceId = Guid.NewGuid(), ts = DateTime.UtcNow, DataCatalog = DataCatalog.TelemetryData,
            IngestionKey = "seed", MsgBody = new() { ["temperature"] = 21.5 }
        };
        Assert.True((await storage.StoreTelemetryAsync(message)).result);
        message.ts = message.ts.AddSeconds(1);
        message.IngestionKey = "integer";
        message.MsgBody["temperature"] = 22L;
        Assert.True((await storage.StoreTelemetryAsync(message)).result);
        Assert.True(await storage.VerifyStoredBatchAsync([message], timeout.Token));
        message.MsgBody["temperature"] = 23L;
        Assert.False(await storage.VerifyStoredBatchAsync([message], timeout.Token));
        message.ts = message.ts.AddSeconds(1);
        message.IngestionKey = "rounded";
        message.MsgBody["temperature"] = 9_007_199_254_740_993L;
        Assert.True((await storage.StoreTelemetryAsync(message)).result);
        Assert.False(await storage.VerifyStoredBatchAsync([message], timeout.Token));
    }

    /// <summary>重启首批缺少重投头。只核对指定窗口，不能重写、跳过未落盘消息或执行不确定的规则。</summary>
    [Theory]
    [InlineData("complete")]
    [InlineData("missing")]
    [InlineData("rules")]
    [InlineData("offset")]
    [InlineData("timestamp")]
    [InlineData("payload")]
    [InlineData("malformed")]
    [InlineData("byteBudget")]
    [InlineData("singleOverBudget")]
    [InlineData("roundedInteger")]
    [InlineData("exactInteger")]
    [InlineData("lateMount")]
    [InlineData("preview")]
    [InlineData("previewMissing")]
    [InlineData("previewRules")]
    [InlineData("previewAbsentGroup")]
    public async Task SonnetMQ_AuditedRestart_VerifiesEntireWindowBeforeAck(string scenario)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var device = Guid.NewGuid();
        var start = new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc);
        var settings = new AppSettings
        {
            ConnectionStrings = new() { ["TelemetryStorage"] = $"Data Source={Path.Combine(_root, "restart")}" }
        };
        var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        var windowSize = scenario == "singleOverBudget" ? 1 : 2;
        var preview = scenario.StartsWith("preview", StringComparison.Ordinal);
        using var startup = new CancellationTokenSource();
        var lifetime = new TestStartupLifetime(startup.Token);
        var checks = 0;
        var effects = 0;
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, opt =>
        {
            opt.HasNoTelemetryRulesAsync = messages =>
            {
                checks++;
                return Task.FromResult(scenario is not ("rules" or "previewRules") && messages.Count == windowSize);
            };
            opt.RunRules = (_, _, _) => { effects++; return Task.CompletedTask; };
        }, services =>
        {
            if (scenario == "lateMount")
                services.AddSingleton<IHostApplicationLifetime>(lifetime);
            services.AddSingleton<IStorage>(storage);
            services.Configure<SonnetMqEventBusOptions>(o =>
            {
                if (preview)
                {
                    o.PauseTelemetryConsumption = true;
                    o.TelemetryPreviewOffset = 0;
                    o.TelemetryPreviewCount = windowSize;
                    return;
                }
                o.TelemetryReconcileStartOffset = scenario == "offset" ? 1 : 0;
                o.TelemetryReconcileCount = windowSize;
                if (scenario is "byteBudget" or "singleOverBudget")
                    o.TelemetryBatchMaxBytes = 1;
            });
        });
        var client = provider.GetRequiredService<SndbMqClient>();
        if (preview && scenario != "previewAbsentGroup")
            Assert.Equal(0, await client.EnsureConsumerGroupAsync(topic, "iotsharp", token));
        for (var i = 0; i < 3; i++)
        {
            var message = new PlayloadData
            {
                DeviceId = device, ts = start.AddSeconds(i), DataCatalog = DataCatalog.TelemetryData,
                MsgBody = new() { ["temperature"] = 21.5 + i, ["version"] = "test" }
            };
            if (i == 1 && scenario is "exactInteger" or "roundedInteger")
                message.MsgBody["temperature"] = scenario == "exactInteger" ? 22L : 9_007_199_254_740_993L;
            var bytes = scenario == "malformed" && i == 1 ? "{"u8.ToArray() : Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(message));
            await client.PublishAsync(topic, bytes, cancellationToken: token);
            if (i == 2 || i == 1 && scenario is "missing" or "previewMissing")
                continue;
            message.IngestionKey = $"sonnetmq:telemetry:{topic}:{i}";
            if (i == 1 && scenario == "timestamp")
                message.ts = message.ts.AddMilliseconds(1);
            if (i == 1 && scenario == "payload")
                message.MsgBody["version"] = "wrong";
            Assert.True((await storage.StoreTelemetryAsync(message)).result);
        }
        using var observations = ObserveDeliveries(out var counts);
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        var pipeline = provider.GetRequiredService<EventBusOption>();
        var check = pipeline.HasNoTelemetryRulesAsync;
        if (scenario == "lateMount")
            pipeline.HasNoTelemetryRulesAsync = null;
        await worker.StartAsync(token);
        try
        {
            var health = provider.GetRequiredService<HealthCheckService>();
            if (scenario == "lateMount")
            {
                await lifetime.Waiting.Task.WaitAsync(token);
                Assert.Equal(0, (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
                Assert.Equal(0, effects);
                pipeline.HasNoTelemetryRulesAsync = check;
                startup.Cancel();
            }
            var success = scenario is "complete" or "exactInteger" or "lateMount";
            for (int i = 0; i < 100; i++)
            {
                var status = await health.CheckHealthAsync(c => c.Tags.Contains("ready"), token);
                if (preview ? status.Entries["SonnetMQ subscriptions"].Description?.Contains("核验预览", StringComparison.Ordinal) == true
                    : status.Status == HealthStatus.Unhealthy || counts.GetValueOrDefault("completed") > 0)
                    break;
                await Task.Delay(50, token);
            }
            var final = await health.CheckHealthAsync(c => c.Tags.Contains("ready"), token);
            Assert.Equal(success ? HealthStatus.Healthy : HealthStatus.Unhealthy, final.Status);
            if (preview)
                Assert.Contains(scenario == "preview" ? "核验预览通过" : "核验预览未通过",
                    final.Entries["SonnetMQ subscriptions"].Description);
            Assert.Equal(success ? 3 : 0, (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
            Assert.Equal(success ? 2 : 0, counts.GetValueOrDefault("reconciled"));
            Assert.Equal(success ? 1 : 0, counts.GetValueOrDefault("completed"));
            Assert.Equal(success ? 2 : 0, effects);
            Assert.Equal(success ? 2 : scenario is "rules" or "preview" or "previewRules" ? 1 : 0, checks);
            if (scenario == "previewAbsentGroup")
                Assert.False((await client.GetStatsAsync(topic, token)).ConsumerOffsets.ContainsKey("iotsharp"));
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", token)).NextOffset);
            var rows = await storage.LoadTelemetryAsync(device, "temperature", start, start.AddSeconds(4), TimeSpan.Zero, Aggregate.None);
            Assert.Equal(success ? 3 : scenario is "missing" or "previewMissing" ? 1 : 2, rows.Count);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await worker.StopAsync(stop.Token);
        }
    }

    /// <summary>模拟宿主先注册后台服务、后构建规则管线并发出启动信号。</summary>
    private sealed class TestStartupLifetime(CancellationToken started, CancellationToken stopping = default) : IHostApplicationLifetime
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted { get { Waiting.TrySetResult(); return started; } }
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => throw new InvalidOperationException();
    }

    /// <summary>维护期间两条遥测订阅保留原位点，属性仍能发布、处理和确认，就绪检查明确报告主动暂停。</summary>
    [Fact]
    public async Task SonnetMQ_PauseTelemetryConsumption_PreservesBothQueuesAndProcessesAttributes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        const string topic = "iotsharp.services.datastream.telemetrydata";
        const string recovery = topic + ".recovery";
        const string attributes = "iotsharp.services.datastream.attributedata";
        var subscriber = new FailingAttributeSubscriber();
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, register: services =>
        {
            services.Configure<SonnetMqEventBusOptions>(o => o.PauseTelemetryConsumption = true);
            services.AddSingleton<ISubscriber>(subscriber);
        });
        var client = provider.GetRequiredService<SndbMqClient>();
        var publisher = provider.GetRequiredService<IPublisher>();
        var message = new PlayloadData
        {
            DeviceId = Guid.NewGuid(), ts = DateTime.UnixEpoch.AddDays(1),
            DataCatalog = DataCatalog.TelemetryData, DataSide = DataSide.ClientSide,
            MsgBody = new() { ["value"] = 42 }
        };
        Assert.Equal(0, await client.EnsureConsumerGroupAsync(topic, "iotsharp", token));
        await publisher.PublishTelemetryData(message).WaitAsync(token);
        await client.PublishAsync(recovery, Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(message)),
            new Dictionary<string, string> { ["x-original-topic"] = topic, ["x-original-offset"] = "0" }, token);
        message.DataCatalog = DataCatalog.AttributeData;
        await publisher.PublishAttributeData(message).WaitAsync(token);
        await ConsumeAsync(provider, attributes, 1, token);
        Assert.Equal(message.ts, Assert.Single(subscriber.Attempts));

        var main = await client.GetStatsAsync(topic, token);
        var parked = await client.GetStatsAsync(recovery, token);
        Assert.Equal(1, main.NextOffset);
        Assert.Equal(0, main.ConsumerOffsets["iotsharp"]);
        Assert.Equal(1, parked.NextOffset);
        Assert.False(parked.ConsumerOffsets.ContainsKey("iotsharp"));
        var health = provider.GetRequiredService<HealthCheckService>();
        var report = await health.CheckHealthAsync(check => check.Tags.Contains("ready"), token);
        var entry = report.Entries["SonnetMQ subscriptions"];
        Assert.Equal(HealthStatus.Unhealthy, entry.Status);
        Assert.Contains("主动暂停", entry.Description);
        Assert.Contains("telemetry-data", entry.Description);
        Assert.Contains("telemetry-recovery", entry.Description);
        Assert.DoesNotContain("异常停止", entry.Description);
    }

    /// <summary>配置冲突必须在构建订阅工作器时失败，不能在维护启动时执行对账确认。</summary>
    [Fact]
    public async Task SonnetMQ_PauseTelemetryConsumption_RejectsReconciliation()
    {
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, register: services =>
            services.Configure<SonnetMqEventBusOptions>(o =>
            {
                o.PauseTelemetryConsumption = true;
                o.TelemetryReconcileStartOffset = 0;
                o.TelemetryReconcileCount = 1;
            }));
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetServices<IHostedService>().ToArray());
        Assert.Contains("暂停遥测消费与启动对账不能同时启用", error.Message);
    }

    /// <summary>复现先完成写入及首条规则、再在下一条的第二类规则查询遭遇过载的顺序。</summary>
    [Fact]
    public async Task SonnetMQ_LookupOverload_ContinuesAtExactReadAndConfirmsOnce()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        const string topic = "iotsharp.services.datastream.telemetrydata";
        var token = timeout.Token;
        var devices = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var effects = new ConcurrentQueue<(Guid, EventType)>();
        var storage = new RecordingTelemetryStorage();
        var attempts = 0;
        await using var provider = CreateConsumer(storage, 0, opt =>
        {
            opt.RunRules = async (id, _, kind) =>
            {
                if (id == devices[1] && kind == EventType.TelemetryArray)
                {
                    await FlowRuleProcessor.ReadRuleLookupAsync(() => ++attempts <= 4
                        ? throw new SndbServerException("sql_overloaded", "admission", HttpStatusCode.OK)
                        : Task.FromResult(true), SonnetDbWriteRecovery.DispatchToken);
                }
                effects.Enqueue((id, kind));
            };
        }, services => services.Configure<SonnetMqEventBusOptions>(o => o.TelemetryPullBatchSize = 2));
        var client = provider.GetRequiredService<SndbMqClient>();
        foreach (var id in devices)
            await client.PublishAsync(topic, Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(
                new PlayloadData { DeviceId = id, MsgBody = new() { ["value"] = 1 } })), cancellationToken: token);
        await ConsumeAsync(provider, topic, devices.Length, token);
        Assert.Equal(5, attempts);
        Assert.Equal(new[] { 2, 2, 1 }, storage.Batches.Select(b => b.Length));
        Assert.Equal(devices, storage.Batches.SelectMany(b => b).Select(row => row.DeviceId));
        Assert.Equal(devices.SelectMany(id => new[] { (id, EventType.Telemetry), (id, EventType.TelemetryArray) }), effects);
        Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", token)).NextOffset);
        Assert.Equal(0, (await client.GetStatsAsync(topic + ".recovery", token)).NextOffset);
        var status = await provider.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(check => check.Tags.Contains("ready"), token);
        Assert.Equal(HealthStatus.Healthy, status.Status);
    }

    /// <summary>按载荷切分的各批必须覆盖原连续消息，超大消息单独执行。主队列忽略伪造的恢复身份。</summary>
    [Theory]
    [InlineData(0, "5")]
    [InlineData(1, "1,1,1,1,1")]
    [InlineData(2, "2,1,2")]
    [InlineData(3, "2,1,2")]
    public async Task SonnetMQ_TelemetryBudget_ConfirmsOnlyDispatchedBytes(int multiple, string batches)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        var storage = new RecordingTelemetryStorage();
        var deviceId = Guid.NewGuid();
        byte[] Report(string text) => Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(new PlayloadData
        {
            DeviceId = deviceId,
            ts = DateTime.UnixEpoch,
            MsgBody = new() { ["state"] = text }
        }));
        var small = Report("a");
        var large = Report(new string('b', 2048));
        await using var provider = CreateConsumer(storage, multiple * small.Length);
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var headers = new Dictionary<string, string> { ["x-original-topic"] = topic, ["x-original-offset"] = "900" };
        foreach (var payload in new[] { small, small, large, small, small })
            await client.PublishAsync(topic, payload, headers, timeout.Token);

        await ConsumeAsync(provider, topic, 5, timeout.Token);
        Assert.Equal(batches, string.Join(",", storage.Batches.Select(batch => batch.Length)));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => $"sonnetmq:telemetry:{topic}:{i}"),
            storage.Batches.SelectMany(batch => batch).Select(message => message.IngestionKey));
        Assert.All(storage.Batches.SelectMany(batch => batch), message => Assert.False(message.IsRecoveryReplay));
    }

    /// <summary>缺失、跨主题及非法原始位点都不能作为摄取键，合法历史恢复消息仍能对账。</summary>
    [Fact]
    public async Task SonnetMQ_Recovery_RequiresOriginalTelemetryIdentity()
    {
        using var observations = ObserveDeliveries(out var counts);
        const string source = "iotsharp.services.datastream.telemetrydata";
        const string topic = source + ".recovery";
        var storage = new RecordingTelemetryStorage();
        await using var provider = CreateConsumer(storage, 0);
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        byte[] payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(new PlayloadData
        {
            DeviceId = Guid.NewGuid(), MsgBody = new() { ["reading"] = 7 }
        }));
        foreach (var (origin, offset) in new[] { (source, "42"), (topic, "43"), (source, "-1"), (source, " +1"),
            (source, "9223372036854775808"), (source, ""), (source, "0") })
        {
            var headers = new Dictionary<string, string> { ["x-original-topic"] = origin };
            if (offset.Length > 0)
                headers["x-original-offset"] = offset;
            await client.PublishAsync(topic, payload, headers, timeout.Token);
        }
        await ConsumeAsync(provider, topic, 7, timeout.Token);
        var rows = storage.Batches.SelectMany(batch => batch).ToArray();
        Assert.Equal(new[] { $"sonnetmq:telemetry:{source}:42", $"sonnetmq:telemetry:{source}:0" }, rows.Select(m => m.IngestionKey));
        Assert.All(rows, message => Assert.True(message.IsRecoveryReplay));
        Assert.Equal(5, (await client.GetStatsAsync(topic + ".errors", timeout.Token)).NextOffset);
        Assert.Equal(5, counts["invalid"]);
        Assert.Equal(2, counts["completed"]);
    }

    /// <summary>按处理结果收集本例的实际计数，测试程序集禁用用例间并行。</summary>
    private static MeterListener ObserveDeliveries(out ConcurrentDictionary<string, long> counts)
    {
        var results = counts = new ConcurrentDictionary<string, long>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing" && instrument.Name is "delivery.messages" or "telemetry.dead_letters")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, count, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is string outcome)
                    results.AddOrUpdate(outcome, count, (_, previous) => previous + count);
                else if (instrument.Name == "telemetry.dead_letters" && tag.Key == "reason")
                    results.AddOrUpdate($"isolated.{tag.Value}", count, (_, previous) => previous + count);
        });
        listener.Start();
        return listener;
    }

    /// <summary>单个自定义处理器可能已替换默认空委托，不能通过调用数判定内置管线。</summary>
    [Fact]
    public void SonnetMQ_RuleCheck_DoesNotOverrideExistingHandler()
    {
        var options = new EventBusOption { RunRules = (_, _, _) => Task.CompletedTask };
        options.ConfigureTelemetryRuleCheck((_, _, _) => Task.CompletedTask,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
        Assert.Null(options.HasNoTelemetryRulesAsync);
        Assert.Null(options.SelectTelemetryRuleMessagesAsync);
    }

    /// <summary>混合批次仅筛选规则派发，存储和 ACK 仍覆盖全部消息。预查中追加处理器时须恢复全部回调。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonnetMQ_MixedRules_FilterOnlyRuleCallbacksAndRespectPipelineChanges(bool changePipeline)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var other = Guid.NewGuid();
        var storage = new RecordingTelemetryStorage();
        var calls = new ConcurrentQueue<(Guid Device, EventType Kind)>();
        var extra = 0;
        var checks = 0;
        var metrics = new ConcurrentQueue<(string Mode, string Reason, long Count)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing" && instrument.Name == "rules.precheck.messages")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
            metrics.Enqueue(((string)tags[0].Value!, (string)tags[1].Value!, count)));
        listener.Start();
        await using var provider = CreateConsumer(storage, 0, options =>
        {
            EventBusOption.RunRulesEventHander builtIn = (id, _, kind) =>
            {
                calls.Enqueue((id, kind));
                return Task.CompletedTask;
            };
            options.ConfigureTelemetryRuleCheck(builtIn, _ => throw new InvalidOperationException("不应重复整批判断"), messages =>
            {
                checks++;
                if (changePipeline)
                    options.RunRules += (_, _, _) => { extra++; return Task.CompletedTask; };
                IReadOnlyCollection<PlayloadData> selected = messages.Where(m => m.DeviceId != other).ToArray();
                return Task.FromResult((selected, "binding"));
            });
            options.RunRules += builtIn;
        });
        var client = provider.GetRequiredService<SndbMqClient>();
        var devices = new[] { a, other, b, a, other };
        foreach (var id in devices)
            await client.PublishAsync(topic, Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(
                new PlayloadData { DeviceId = id, MsgBody = new() { ["value"] = 42 } })), cancellationToken: token);
        await ConsumeAsync(provider, topic, devices.Length, token);
        Assert.Equal(devices, Assert.Single(storage.Batches).Select(m => m.DeviceId));
        Assert.Equal(1, checks);
        var dispatched = changePipeline ? devices : new[] { a, b, a };
        Assert.Equal(dispatched.SelectMany(id => new[] { (id, EventType.Telemetry), (id, EventType.TelemetryArray) }), calls);
        Assert.Equal(changePipeline ? 10 : 0, extra);
        Assert.Equal(changePipeline ? ("all", "pipeline_changed", 5L) : ("partial", "binding", 3L), Assert.Single(metrics));
    }

    /// <summary>设备 B 先结束时也不能越过仍在执行的 A。任一设备失败后等待在途规则，不确认或重放整批。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonnetMQ_ParallelRules_ConfirmOnlyAfterAllDevicesFinish(bool fail)
    {
        const string topic = "iotsharp.services.datastream.telemetrydata";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deviceB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentQueue<(Guid Device, EventType Kind)>();
        var storage = new RecordingTelemetryStorage();
        await using var provider = CreateConsumer(storage, 0, options =>
        {
            options.TelemetryRuleConcurrency = 2;
            options.RunRules = async (id, _, kind) =>
            {
                seen.Enqueue((id, kind));
                if (id == a && kind == EventType.Telemetry)
                    await releaseA.Task.WaitAsync(token);
                if (id == b && kind == EventType.TelemetryArray)
                {
                    deviceB.TrySetResult();
                    if (fail)
                        throw SonnetDbWriteRecovery.AfterTelemetryStorageWrites(new IOException("rule write unknown"));
                }
            };
        });
        var client = provider.GetRequiredService<SndbMqClient>();
        // 失败场景只保留两条在途消息，避免把回调内的信号误当成调度器已经观察到失败。
        // 失败后停止派发后缀由 TelemetryRuleDispatcherTests 的同步故障用例验证。
        foreach (var id in fail ? new[] { a, b } : new[] { a, b, a })
            await client.PublishAsync(topic, Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(
                new PlayloadData { DeviceId = id, MsgBody = new() { ["value"] = 42 } })), cancellationToken: token);

        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        await worker.StartAsync(token);
        try
        {
            await deviceB.Task.WaitAsync(token);
            Assert.Equal(1, storage.BatchWrites);
            Assert.Single(seen.Where(e => e.Device == a));
            Assert.Equal(0, (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
            releaseA.TrySetResult();
            for (int attempt = 0; attempt < 80; attempt++)
            {
                var offset = (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp");
                if (fail ? seen.Count >= 4 : offset == 3)
                    break;
                await Task.Delay(50, token);
            }
            if (fail)
                await Task.Delay(300, token);
            Assert.Equal(fail ? 0 : 3, (await client.GetStatsAsync(topic, token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
            Assert.Equal(1, storage.BatchWrites);
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".recovery", token)).NextOffset);
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".dlq", token)).NextOffset);
            var pair = new[] { EventType.Telemetry, EventType.TelemetryArray };
            Assert.Equal(fail ? pair : pair.Concat(pair), seen.Where(e => e.Device == a).Select(e => e.Kind));
            Assert.Equal(pair, seen.Where(e => e.Device == b).Select(e => e.Kind));
        }
        finally
        {
            releaseA.TrySetResult();
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>从服务注册到实际拉取和写入核对诊断窗口，确保异步订阅能继承窗口且不会泄露设备或字段。</summary>
    [Fact]
    public async Task SonnetMQ_WriteDiagnostics_FlushCompleteBatchWithoutIdentifiers()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var logger = new BatchSummaryLogger();
        var settings = new AppSettings
        {
            ConnectionStrings = new() { ["TelemetryStorage"] = $"Data Source={Path.Combine(_root, "write-summary")}" }
        };
        var storage = new SonnetDBStorage(NullLogger<SonnetDBStorage>.Instance, Options.Create(settings));
        var id = Guid.NewGuid();
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, register: services =>
        {
            services.AddSingleton<ILogger<SonnetMqEventBusWorker>>(logger);
            services.AddSingleton<IStorage>(storage);
            services.Configure<SonnetMqEventBusOptions>(o => o.ProcessingDiagnosticsSeconds = 3);
        });
        var publisher = provider.GetRequiredService<IPublisher>();
        await publisher.PublishTelemetryData(new PlayloadData
        {
            DeviceId = id, ts = DateTime.UtcNow, DataCatalog = DataCatalog.TelemetryData,
            MsgBody = new() { ["private_field"] = 2.5 }
        }).WaitAsync(token);
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        await worker.StartAsync(token);
        try
        {
            var line = await logger.Summary.Task.WaitAsync(token);
            Assert.Contains("Reason=embedded Batches=1 Failed=0 Messages=1 Devices=1 Written=1 Groups=1 Requests=1", line);
            Assert.DoesNotContain("private_field", line);
            Assert.DoesNotContain(id.ToString("N"), line);
            Assert.DoesNotContain(id.ToString("D"), line);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await worker.StopAsync(stop.Token);
        }
    }

    private sealed class BatchSummaryLogger : ILogger<SonnetMqEventBusWorker>
    {
        internal TaskCompletionSource<string> Summary { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.StartsWith("SonnetMQ telemetry writes over ", StringComparison.Ordinal))
                Summary.TrySetResult(line);
        }
    }

    /// <summary>建立真实嵌入式 SonnetMQ 消费者，按需向容器添加本例专用服务。</summary>
    private ServiceProvider CreateConsumer(RecordingTelemetryStorage storage, int budget, Action<EventBusOption>? configure = null,
        Action<IServiceCollection>? register = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        services.AddSingleton<IStorage>(storage);
        var health = services.AddHealthChecks();
        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ, EventBusMQ = EventBusMQ.SonnetMQ, ConsumerThreadCount = 1
            };
            configure?.Invoke(options);
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "events")}";
            options.HealthChecks = health;
            options.UseSonnetMQ();
        });
        services.Configure<SonnetMqEventBusOptions>(options => options.TelemetryBatchMaxBytes = budget);
        register?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task ConsumeAsync(ServiceProvider provider, string topic, long expected, CancellationToken token)
    {
        var client = provider.GetRequiredService<SndbMqClient>();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        await worker.StartAsync(token);
        try
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                var stats = await client.GetStatsAsync(topic, token);
                if (stats.ConsumerOffsets.GetValueOrDefault("iotsharp") == expected)
                    return;
                await Task.Delay(100, token);
            }
            Assert.Fail($"Consumer did not reach {expected}.");
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>集中验证 RecordingTelemetryStorage 相关的测试行为。</summary>
    private sealed class RecordingTelemetryStorage()
        : EFStorage(NullLogger<EFStorage>.Instance, null!, Options.Create(new AppSettings()))
    {
        private int _batchWrites;
        private int _individualWrites;

        public int BatchWrites => Volatile.Read(ref _batchWrites);
        public ConcurrentQueue<PlayloadData[]> Batches { get; } = new();
        public int IndividualWrites => Volatile.Read(ref _individualWrites);

        /// <summary>验证 StoreTelemetryAsync 对应的测试场景。</summary>
        public override Task<(bool result, List<TelemetryData> telemetries)> StoreTelemetryAsync(PlayloadData msg)
        {
            Interlocked.Increment(ref _individualWrites);
            return Task.FromResult<(bool, List<TelemetryData>)>((true, []));
        }

        /// <summary>验证 StoreTelemetryBatchAsync 对应的测试场景。</summary>
        public override Task<TelemetryBatchStoreResult> StoreTelemetryBatchAsync(IReadOnlyCollection<PlayloadData> messages)
        {
            Interlocked.Increment(ref _batchWrites);
            Batches.Enqueue(messages.ToArray());
            return Task.FromResult(new TelemetryBatchStoreResult(true, [], messages.Count));
        }
    }

    /// <summary>验证 SonnetMQ_AttributeFailure_ConfirmsOnlyCompletedPrefix 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetMQ_AttributeFailure_ConfirmsOnlyCompletedPrefix()
    {
        const string topic = "iotsharp.services.datastream.attributedata";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEasyCaching(options => options.UseInMemory("CachingUseIn-InMemory"));
        var storage = new RecordingTelemetryStorage();
        services.AddSingleton<IStorage>(storage);
        var healthChecks = services.AddHealthChecks();
        var subscriber = new FailingAttributeSubscriber();
        services.AddEventBus(options =>
        {
            options.AppSettings = new AppSettings
            {
                EventBus = EventBusFramework.SonnetMQ,
                EventBusMQ = EventBusMQ.SonnetMQ,
                ConsumerThreadCount = 1
            };
            options.EventBusMQ = $"Data Source={Path.Combine(_root, "attribute-events")}";
            options.HealthChecks = healthChecks;
            options.UseSonnetMQ();
        });
        services.AddSingleton<ISubscriber>(subscriber);

        await using var provider = services.BuildServiceProvider();
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        var client = provider.GetRequiredService<SndbMqClient>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var publisher = provider.GetRequiredService<IPublisher>();
        var device = Guid.NewGuid();
        var timestamp = new DateTime(2026, 11, 25, 1, 0, 0, DateTimeKind.Utc);
        var timestamps = new[] { timestamp, timestamp.AddSeconds(-1), timestamp };
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var sourceTime in timestamps)
        {
            await publisher.PublishAttributeData(new PlayloadData
            {
                DeviceId = device,
                ts = sourceTime,
                DataCatalog = DataCatalog.AttributeData,
                DataSide = DataSide.ClientSide,
                MsgBody = new Dictionary<string, object> { ["counter"] = 1 }
            });
        }

        await worker.StartAsync(timeout.Token);
        try
        {
            await subscriber.FailureReached.Task.WaitAsync(timeout.Token);
            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var stats = await client.GetStatsAsync(topic, timeout.Token);
                // 根据当前测试条件选择对应的验证路径。
                if (stats.ConsumerOffsets.GetValueOrDefault("iotsharp") == 1)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250), timeout.Token);
            Assert.Equal(1, (await client.GetStatsAsync(topic, timeout.Token)).ConsumerOffsets.GetValueOrDefault("iotsharp"));
            Assert.Equal(0, (await client.GetStatsAsync(topic + ".errors", timeout.Token)).NextOffset);
            Assert.Equal(timestamps[..2], subscriber.Attempts.ToArray());
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>宿主先发出停止信号时，属性订阅只确认已经完成的首条，保留同一拉取批次内的剩余消息。</summary>
    [Fact]
    public async Task SonnetMQ_ApplicationStopping_DrainsOnlyCompletedAttributePrefix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stopping = new CancellationTokenSource();
        var token = deadline.Token;
        const string topic = "iotsharp.services.datastream.attributedata";
        var subscriber = new FailingAttributeSubscriber { OnFirst = stopping.Cancel };
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, register: services =>
        {
            services.AddSingleton<ISubscriber>(subscriber);
            services.AddSingleton<IHostApplicationLifetime>(new TestStartupLifetime(new CancellationToken(true), stopping.Token));
        });
        var client = provider.GetRequiredService<SndbMqClient>();
        var payload = Encoding.UTF8.GetBytes(JsonObjectSerializer.Serialize(
            new PlayloadData { DeviceId = Guid.NewGuid(), MsgBody = new() { ["value"] = 1 } }));
        await client.PublishAsync(topic, payload, cancellationToken: token);
        await client.PublishAsync(topic, payload, cancellationToken: token);
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<SonnetMqEventBusWorker>());
        await worker.StartAsync(token);
        try
        {
            await worker.ExecuteTask!.WaitAsync(token);
            Assert.Single(subscriber.Attempts);
            var stats = await client.GetStatsAsync(topic, token);
            Assert.Equal(1, stats.ConsumerOffsets["iotsharp"]);
            Assert.Equal(2, stats.NextOffset);
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await worker.StopAsync(shutdown.Token);
        }
    }

    /// <summary>集中验证 FailingAttributeSubscriber 相关的测试行为。</summary>
    private sealed class FailingAttributeSubscriber : ISubscriber
    {
        internal Action? OnFirst { get; init; }
        internal readonly ConcurrentQueue<DateTime> Attempts = new();
        internal readonly TaskCompletionSource FailureReached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>验证 StoreAttributeData 对应的测试场景。</summary>
        public Task StoreAttributeData(PlayloadData msg)
        {
            Attempts.Enqueue(msg.ts);
            if (Attempts.Count == 1)
                OnFirst?.Invoke();
            if (Attempts.Count == 2)
            {
                FailureReached.TrySetResult();
                throw new IOException("Synthetic attribute write response loss.");
            }
            return Task.CompletedTask;
        }

        /// <summary>验证 StoreTelemetryData 对应的测试场景。</summary>
        public Task StoreTelemetryData(PlayloadData msg) => Task.CompletedTask;
        /// <summary>验证 StoreTelemetryDataBatch 对应的测试场景。</summary>
        public Task StoreTelemetryDataBatch(IReadOnlyCollection<PlayloadData> messages) => Task.CompletedTask;
        /// <summary>验证 OccurredAlarm 对应的测试场景。</summary>
        public Task OccurredAlarm(CreateAlarmDto alarmDto) => Task.CompletedTask;
        /// <summary>验证 DeleteDevice 对应的测试场景。</summary>
        public Task DeleteDevice(Guid deviceId) => Task.CompletedTask;
        /// <summary>封装 CreateDevice 使用的测试辅助逻辑。</summary>
        public Task CreateDevice(Guid deviceId) => Task.CompletedTask;
        /// <summary>验证 Connect 对应的测试场景。</summary>
        public Task Connect(Guid deviceId, ConnectStatus status) => Task.CompletedTask;
        /// <summary>验证 Active 对应的测试场景。</summary>
        public Task Active(Guid deviceId, ActivityStatus activity, DateTime? eventTimeUtc) => Task.CompletedTask;
    }

    /// <summary>验证 SonnetDbEasyCaching_WhenRegisteredThroughEasyCaching_PreparesCacheDatabase 对应的测试场景。</summary>
    [Fact]
    public void SonnetDbEasyCaching_WhenRegisteredThroughEasyCaching_PreparesCacheDatabase()
    {
        var services = new ServiceCollection();
        var cachePath = Path.Combine(_root, "cache");

        services.AddEasyCaching(options =>
        {
            options.UseSonnetDB(config =>
            {
                config.ConnectionString = $"Data Source={cachePath}";
                config.Keyspace = "cache";
                config.Namespace = "iotsharp-test";
                config.ExpirationScanInterval = TimeSpan.Zero;
            }, "CachingUseIn-SonnetDB");
        });

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IEasyCachingProviderFactory>();
        var cache = factory.GetCachingProvider("CachingUseIn-SonnetDB");
        cache.Set("startup-probe", "ok", TimeSpan.FromMinutes(1));

        Assert.True(Directory.Exists(cachePath));
        Assert.Equal("ok", cache.Get<string>("startup-probe").Value);
    }

    /// <summary>验证 SonnetDbBlobStorage_WhenConstructed_PreparesObjectDatabaseAndBucket 对应的测试场景。</summary>
    [Fact]
    public async Task SonnetDbBlobStorage_WhenConstructed_PreparesObjectDatabaseAndBucket()
    {
        var objectPath = Path.Combine(_root, "objects");
        var objectConnectionString = $"Data Source={objectPath}";
        var blobStorage = "sonnetdb://blob?bucket=iotsharp-blob-storage&connectionString="
                          + Uri.EscapeDataString(objectConnectionString);

        var parsed = SonnetDbBlobStorage.ParseConnectionString(blobStorage);
        using var storage = new SonnetDbBlobStorage(parsed.ConnectionString, parsed.Bucket);
        using var client = new SndbObjectStorageClient(objectConnectionString);
        var buckets = await client.ListBucketsAsync();

        Assert.True(Directory.Exists(objectPath));
        Assert.Contains(buckets, bucket => bucket.Name == "iotsharp-blob-storage");
    }

    /// <summary>封装 TryDeleteDirectory 使用的测试辅助逻辑。</summary>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            // 根据当前测试条件选择对应的验证路径。
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        // 捕获预期异常，继续完成当前测试的清理和断言。
        catch
        {
            // 测试清理失败不影响真实断言结果。
        }
    }
}
