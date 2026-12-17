#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SonnetDB.Data;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>验证批量规则预查只在所有设备都确定无规则时跳过逐条处理。</summary>
public sealed class SonnetDbFlowRuleProcessorTests
{
    /// <summary>在分块边界之外放入缓存命中和绑定，确保不漏查尾块，也不沿用上批的空结果。</summary>
    [Fact]
    public async Task EmptyRuleCheck_ChunkedBatch_ObservesLastDeviceAndIgnoresUnrelatedBindings()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ordered = SonnetDbWriteRecovery.Enable(stop.Token);
        var root = Directory.CreateTempSubdirectory("iotsharp-rule-check-");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
            services.AddDbContext<ApplicationDbContext>(o => o.UseSonnetDB($"Data Source={Path.Combine(root.FullName, "db")}"));
            var settings = new AppSettings
            {
                CachingUseIn = CachingUseIn.SonnetDB,
                CachingUseSonnetDBKeyspace = "cache",
                CachingUseSonnetDBNamespace = "iotsharp-test"
            };
            services.AddEasyCaching(options => options.UseSonnetDB(config =>
            {
                config.ConnectionString = $"Data Source={Path.Combine(root.FullName, "cache")}";
                config.Keyspace = settings.CachingUseSonnetDBKeyspace;
                config.Namespace = settings.CachingUseSonnetDBNamespace;
                config.ExpirationScanInterval = TimeSpan.Zero;
            }, "CachingUseIn-SonnetDB"));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync(stop.Token);
            var factory = provider.GetRequiredService<IEasyCachingProviderFactory>();
            var processor = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
                provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null!, factory);
            var first = new PlayloadData { DeviceId = Guid.NewGuid() };
            // 首次执行可能包含 EF 模型及查询编译，先预热再检查限时路径。
            _ = await processor.HasNoTelemetryRulesAsync([first]);
            Assert.True(await processor.HasNoTelemetryRulesAsync([first]), "单设备空绑定");
            var batch = Enumerable.Repeat(first, 513)
                .Concat(Enumerable.Range(0, 512).Select(_ => new PlayloadData { DeviceId = Guid.NewGuid() }))
                .ToArray();
            Assert.True(await processor.HasNoTelemetryRulesAsync(batch), "跨块空绑定");

            var last = new Device { Id = batch[^1].DeviceId, Name = "last" };
            static DeviceRule Bind(Device device, EventType mount) => new()
            {
                Device = device,
                FlowRule = new FlowRule { RuleId = Guid.NewGuid(), Name = mount.ToString(), MountType = mount }
            };
            db.DeviceRules.AddRange(Bind(new Device { Name = "outside" }, EventType.Telemetry),
                Bind(last, EventType.Attribute));
            await db.SaveChangesAsync(stop.Token);
            // 空绑定预热不会编译带导航属性的查询。用另一台设备预热非空表分支，再测完整跨块预查。
            _ = await processor.HasNoTelemetryRulesAsync([first]);
            Assert.True(await processor.HasNoTelemetryRulesAsync(batch), "无关设备与属性绑定");

            db.DeviceRules.Add(Bind(last, EventType.TelemetryArray));
            await db.SaveChangesAsync(stop.Token);
            Assert.False(await processor.HasNoTelemetryRulesAsync(batch));

            batch[^1] = new PlayloadData { DeviceId = Guid.NewGuid() };
            Assert.True(await processor.HasNoTelemetryRulesAsync(batch), "尾块设备更换");
            factory.GetCachingProvider("CachingUseIn-SonnetDB").Set(
                $"ruleid_{batch[^1].DeviceId}_Telemetry", new[] { Guid.NewGuid() }, TimeSpan.FromMinutes(1));
            Assert.False(await processor.HasNoTelemetryRulesAsync(batch));

            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.HasNoTelemetryRulesAsync([first]));
        }
        finally
        {
            if (root.Exists && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                && root.Name.StartsWith("iotsharp-rule-check-", StringComparison.Ordinal) && root.LinkTarget == null)
                root.Delete(recursive: true);
        }
    }

    /// <summary>规则 ID 查询允许有限次准入重试，明确的非瞬时错误必须立即上抛。</summary>
    [Theory]
    [InlineData("sql_overloaded", 2, 3)]
    [InlineData("sql_admission_timeout", 4, 5)]
    [InlineData("sql_write_recovery_required", 1, 2)]
    [InlineData("sql_invalid", 1, 1)]
    public async Task Lookup_RetriesOnlyTransientReads(string code, int failures, int attempts)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ordered = SonnetDbWriteRecovery.Enable(stop.Token);
        int calls = 0;
        Task<int> Read() => ++calls <= failures
            ? throw new SndbServerException(code, "test", HttpStatusCode.ServiceUnavailable)
            : Task.FromResult(42);

        if (failures < attempts)
            Assert.Equal(42, await FlowRuleProcessor.ReadRuleLookupAsync(Read, stop.Token));
        else
            await Assert.ThrowsAsync<SndbServerException>(() => FlowRuleProcessor.ReadRuleLookupAsync(Read, stop.Token));
        Assert.Equal(attempts, calls);
    }

    /// <summary>停止订阅时中断退避，禁止发起下一次读取。</summary>
    [Fact]
    public async Task Lookup_CancellationDuringBackoff_DoesNotStartAnotherRead()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int calls = 0;
        var lookup = FlowRuleProcessor.ReadRuleLookupAsync<int>(() =>
        {
            calls++;
            throw new SndbServerException("sql_overloaded", "test", HttpStatusCode.ServiceUnavailable);
        }, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup);
        Assert.Equal(1, calls);
    }
}
