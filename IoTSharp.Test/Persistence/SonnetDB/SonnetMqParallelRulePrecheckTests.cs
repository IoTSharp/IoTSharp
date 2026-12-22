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

/// <summary>验证两路只读预查的并发边界、异常优先级和动态绑定。</summary>
public sealed class SonnetMqParallelRulePrecheckTests
{
    [Fact]
    public async Task EmptyDatabaseFinishesFirst_RechecksAfterSlowCache()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var cache = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var check = FlowRuleProcessor.ReadParallelRuleSourcesAsync(
            token => cache.Task.WaitAsync(token),
            _ => Task.FromResult(++reads == 2), CancellationToken.None, deadline.Token);
        Assert.Equal(1, reads);
        Assert.False(check.IsCompleted);
        cache.SetResult(true);
        var result = await check.WaitAsync(deadline.Token);
        Assert.True(result.Complete);
        Assert.True(result.HasBindings);
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task FaultedCache_WaitsForDatabaseAndPreservesAdmissionFailure()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var ordered = SonnetDbWriteRecovery.Enable(deadline.Token);
        var sql = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var check = FlowRuleProcessor.ReadParallelRuleSourcesAsync(_ => throw new InvalidOperationException("cache"),
            token => sql.Task.WaitAsync(token), CancellationToken.None, deadline.Token);
        Assert.False(check.IsCompleted);
        var exception = new SndbServerException("sql_overloaded", "probe", HttpStatusCode.ServiceUnavailable);
        sql.SetException(exception);
        var actual = await Assert.ThrowsAsync<SndbServerException>(() => check.WaitAsync(deadline.Token));
        Assert.Same(exception, actual);
    }

    [Fact]
    public async Task FailedSql_DrainsOutstandingCacheOnCancellation()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var cacheSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> ReadCache(CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), token);
                return true;
            }
            finally
            {
                cacheSettled.TrySetResult();
            }
        }
        var check = FlowRuleProcessor.ReadParallelRuleSourcesAsync(ReadCache, _ => throw new IOException("sql"),
            stop.Token, deadline.Token);
        Assert.False(check.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.True(cacheSettled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task EmptyOrPartialCache_DoesNotConcealNewLiveBinding()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ordered = SonnetDbWriteRecovery.Enable(stop.Token);
        var root = Directory.CreateTempSubdirectory("iotsharp-precheck-");
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDataBaseModelBuilderOptions>(new SonnetDbModelBuilderOptions());
            services.AddDbContext<ApplicationDbContext>(o => o.UseSonnetDB($"Data Source={Path.Combine(root.FullName, "db")}"));
            var settings = new AppSettings { CachingUseIn = CachingUseIn.SonnetDB };
            Assert.False(settings.ParallelRulePrecheck);
            settings.ParallelRulePrecheck = true;
            services.AddEasyCaching(o => o.UseSonnetDB(config =>
            {
                config.ConnectionString = $"Data Source={Path.Combine(root.FullName, "cache")}";
                config.Namespace = settings.CachingUseSonnetDBNamespace;
                config.Keyspace = settings.CachingUseSonnetDBKeyspace;
                config.ExpirationScanInterval = TimeSpan.Zero;
            }, "CachingUseIn-SonnetDB"));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync(stop.Token);
            var factory = provider.GetRequiredService<IEasyCachingProviderFactory>();
            var processor = new FlowRuleProcessor(NullLogger<FlowRuleProcessor>.Instance,
                provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), null!, factory);
            var batch = Enumerable.Range(0, 513).Select(_ => new PlayloadData { DeviceId = Guid.NewGuid() }).ToArray();
            _ = await processor.HasNoTelemetryRulesAsync([batch[0]]);
            Assert.True(await processor.HasNoTelemetryRulesAsync(batch));
            var last = new Device { Id = batch[^1].DeviceId, Name = "bound" };
            db.DeviceRules.Add(new DeviceRule
            {
                Device = last,
                FlowRule = new FlowRule { RuleId = Guid.NewGuid(), Name = "live", MountType = EventType.TelemetryArray }
            });
            await db.SaveChangesAsync(stop.Token);
            _ = await processor.HasNoTelemetryRulesAsync([batch[0]]);
            var bound = await processor.SelectTelemetryRuleMessagesAsync(batch);
            Assert.Same(batch[^1], Assert.Single(bound.Messages));
            Assert.Equal("binding", bound.Reason);
            Assert.True(await processor.HasNoAttributeRulesAsync([batch[0], batch[^1]]));

            factory.GetCachingProvider("CachingUseIn-SonnetDB").Set($"ruleid_{batch[0].DeviceId}_Telemetry",
                new[] { Guid.NewGuid() }, TimeSpan.FromMinutes(1));
            var mixed = await processor.SelectTelemetryRuleMessagesAsync([batch[0], batch[1], batch[^1], batch[0]]);
            Assert.Equal("cache_and_binding", mixed.Reason);
            Assert.Equal(new[] { batch[0], batch[^1], batch[0] }, mixed.Messages);
            Assert.True(await processor.HasNoAttributeRulesAsync([batch[0], batch[^1]]));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.SelectTelemetryRuleMessagesAsync(batch));
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath())
                && root.Name.StartsWith("iotsharp-precheck-", StringComparison.Ordinal) && root.LinkTarget == null)
                root.Delete(recursive: true);
        }
    }
}
