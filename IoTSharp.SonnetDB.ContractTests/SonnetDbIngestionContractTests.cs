using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Configuration;
using SonnetDB.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace IoTSharp.SonnetDB.ContractTests;

/// <summary>用 .NET 11 真实服务端验证 .NET 10 应用发布包的网络请求和队列语义。</summary>
public sealed class SonnetDbIngestionContractTests(ITestOutputHelper log)
{
    /// <summary>同一服务端仅切换事务能力声明，避免用不同主机的运行时间推断收益。</summary>
    [Theory]
    [InlineData("smoke")]
    [InlineData("single")]
    [InlineData("batch")]
    public async Task RemoteAttributesAndAudit(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>对比默认与专用 EF 批大小，逐轮核验属性预读、事务请求、确认位点和设备最新值。</summary>
    [Theory]
    [InlineData("attribute-smoke")]
    [InlineData("attribute-default")]
    [InlineData("attribute-batch")]
    public async Task RemoteAttributeCatchup(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>最小输入先验证水位更新、稀疏及多字段的原生可靠消费。</summary>
    [Theory]
    [InlineData("attribute-profile-smoke")]
    [InlineData("telemetry-1-smoke")]
    [InlineData("telemetry-28-smoke")]
    [InlineData("telemetry-1-combined-smoke")]
    public async Task RemoteShapeSmoke(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>检查仅客户端请求联合摄取时的兼容路径，以及双方均支持时的实际命中。</summary>
    [Theory]
    [InlineData("telemetry-1-ingest-fallback-smoke")]
    [InlineData("telemetry-1-combined-ingest-smoke")]
    public async Task RemoteIngestSmoke(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>先在空窗口上切换格式，验证首次写入、完成后回读和实际能力命中。</summary>
    [Fact]
    public async Task RemoteIncrementalSmoke()
        => await RunIsolatedAsync("telemetry-1-combined-ingest-incremental-smoke");

    /// <summary>载荷、批次数与联合摄取组一致，仅将活动窗口切换为增量保存。</summary>
    [Theory]
    [InlineData("telemetry-1-combined-ingest-incremental")]
    [InlineData("telemetry-28-combined-ingest-incremental")]
    public async Task RemoteIncrementalProfiles(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>两组设备分别进入两条真实的受保护分区。微测先检查独立位点及完整批次。</summary>
    [Fact]
    public async Task RemotePartitionThroughputSmoke()
        => await RunIsolatedAsync("telemetry-1-combined-ingest-incremental-2p-smoke");

    /// <summary>与单分区保持总消息量、设备数、字段宽度和 640 条的确认批大小相同。</summary>
    [Theory]
    [InlineData("telemetry-1-combined-ingest-incremental-2p")]
    [InlineData("telemetry-28-combined-ingest-incremental-2p")]
    public async Task RemotePartitionThroughputProfiles(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>单独分区发生字段冲突时，另一分区须继续产生可回读的摄取凭证和消费进度。</summary>
    [Fact]
    public async Task RemotePartitionIsolationSmoke()
        => await RunIsolatedAsync("telemetry-partitions-smoke");

    /// <summary>在同一组 43 字段上比较全量、同值及一键变化的真实事务成本。</summary>
    [Theory]
    [InlineData("attribute-profile-64")]
    [InlineData("attribute-profile-128")]
    [InlineData("attribute-profile-256")]
    [InlineData("attribute-profile-256-watermark")]
    [InlineData("attribute-profile-256-16")]
    [InlineData("attribute-profile-256-16-watermark")]
    public async Task RemoteAttributeProfiles(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>极小输入先验证重复上报、差量更新和客户端进程重启后的旧值保护。</summary>
    [Fact]
    public async Task RemoteAttributeCacheSmoke()
        => await RunIsolatedAsync("attribute-profile-128-cache-smoke");

    /// <summary>每分区八台设备，每台四十三个键。第二次启动使用相同数据库、设备和独立水位文件。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RemoteAttributeCacheProfiles(int partitions)
        => await RunIsolatedAsync("attribute-profile-128-cache", partitions);

    /// <summary>只允许原生多值写入，未执行 ON CONFLICT 或真实服务端拒绝时测试失败。</summary>
    [Fact]
    public async Task RemoteAttributeNativeCacheSmoke()
        => await RunIsolatedAsync("attribute-profile-128-cache-native-smoke");

    /// <summary>与相同的缓存负载对照，用原生语句处理差量。仍核对独立进程重启后的水位。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RemoteAttributeNativeCacheProfiles(int partitions)
        => await RunIsolatedAsync("attribute-profile-128-cache-native", partitions);

    /// <summary>逐项回读 1 与 28 个字段的真实时序数据，比较原生确认与合并确认。</summary>
    [Theory]
    [InlineData("telemetry-1")]
    [InlineData("telemetry-28")]
    [InlineData("telemetry-1-combined")]
    [InlineData("telemetry-28-combined")]
    [InlineData("telemetry-1-combined-ingest")]
    [InlineData("telemetry-28-combined-ingest")]
    public async Task RemoteTelemetryProfiles(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>独立实例上比较相同设备交错顺序下的写入路径，合成吞吐只作诊断。</summary>
    [Theory]
    [InlineData("telemetry-smoke")]
    [InlineData("telemetry-ordered")]
    [InlineData("telemetry-grouped")]
    [InlineData("telemetry-changing-smoke")]
    [InlineData("telemetry-changing")]
    [InlineData("telemetry-line-smoke")]
    [InlineData("telemetry-line")]
    [InlineData("telemetry-receipt-smoke")]
    [InlineData("telemetry-receipt")]
    public async Task RemoteTelemetryCatchup(string mode)
        => await RunIsolatedAsync(mode);

    /// <summary>重启独立客户端后从同一账本找回混合回执，逐字段复核两个设备的原始物理点。</summary>
    [Fact]
    public async Task RemoteTelemetryReceiptRecovery()
        => await RunIsolatedAsync("telemetry-receipt-lost");

    /// <summary>遮蔽中间点的回执，在每次补查时核对真实 SonnetMQ 位点和最终物理点数。</summary>
    [Fact]
    public async Task RemoteTelemetryReceiptPrefix()
        => await RunIsolatedAsync("telemetry-receipt-prefix");

    /// <summary>每个用例创建专属回环服务、身份和目录，结束后关闭服务并删除合成数据。</summary>
    private async Task RunIsolatedAsync(string mode, int partitions = 1)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var root = Directory.CreateTempSubdirectory("iotsharp-ingest-contract-");
        var secret = Guid.NewGuid().ToString("N");
        var readOnly = Guid.NewGuid().ToString("N");
        try
        {
            bool enableIngest = mode.Contains("-combined-ingest", StringComparison.Ordinal);
            await using var app = global::SonnetDB.Program.BuildApp([
                "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
                "--Kestrel:Endpoints:Http:Url=http://127.0.0.1:0",
                "--SonnetDBServer:DataRoot", Path.Combine(root.FullName, "db"),
                "--SonnetDBServer:EnableMqInboxIngest", enableIngest ? "true" : "false",
                $"--SonnetDBServer:Tokens:{secret}={ServerRoles.Admin}",
                $"--SonnetDBServer:Tokens:{readOnly}={ServerRoles.ReadOnly}",
                "--Logging:LogLevel:Default=Warning"
            ]);
            if (mode == "single")
                app.Use(async (context, next) =>
                {
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.Remove(SqlTransactionDmlBatchProtocol.CapabilityHeader);
                        return Task.CompletedTask;
                    });
                    await next(context);
                });
            await app.StartAsync(deadline.Token);
            try
            {
                var urls = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                var address = new Uri(Assert.Single(urls!.Addresses));
                Assert.True(address.IsLoopback);
                var runId = Guid.NewGuid();
                await RunClientAsync(address.Port, secret, readOnly, mode, root.FullName, runId, deadline.Token, partitions);
                if (mode.StartsWith("attribute-profile-128-cache", StringComparison.Ordinal))
                    await RunClientAsync(address.Port, secret, readOnly, mode, root.FullName, runId, deadline.Token,
                        partitions, resumeCache: true);
                if (mode == "telemetry-receipt-lost")
                    await RunClientAsync(address.Port, secret, readOnly, "telemetry-receipt-resume", root.FullName, runId, deadline.Token);
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(stop.Token);
            }
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget is null && root.Name.StartsWith("iotsharp-ingest-contract-", StringComparison.Ordinal)
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
                root.Delete(recursive: true);
        }
    }

    /// <summary>默认使用同一工作区、同一配置的客户端，允许指定隔离构建的绝对路径。凭据仅在子进程环境传递。</summary>
    private async Task RunClientAsync(int port, string secret, string readOnly, string mode, string root, Guid runId,
        CancellationToken token, int partitions = 1, bool resumeCache = false)
    {
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var filename = OperatingSystem.IsWindows() ? "IoTSharp.Benchmarks.exe" : "IoTSharp.Benchmarks";
        var overridePath = Environment.GetEnvironmentVariable("IOTSHARP_INGEST_CLIENT_EXE");
        if (!string.IsNullOrWhiteSpace(overridePath) && (!Path.IsPathFullyQualified(overridePath)
            || Path.GetFileName(overridePath) != filename || new FileInfo(overridePath).LinkTarget != null))
            throw new InvalidOperationException("隔离构建必须指定实际基准程序的绝对路径。");
        var executable = !string.IsNullOrWhiteSpace(overridePath) ? Path.GetFullPath(overridePath)
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tools",
                "IoTSharp.Benchmarks", "bin", configuration, "net10.0", filename));
        Assert.True(File.Exists(executable), "请先使用同一配置构建 tools/IoTSharp.Benchmarks。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "--sonnetdb-ingestion", port.ToString(System.Globalization.CultureInfo.InvariantCulture), mode }
        };
        start.Environment["IOTSHARP_INGEST_TEST_TOKEN"] = secret;
        start.Environment["IOTSHARP_INGEST_TEST_READER"] = readOnly;
        bool cache = mode.StartsWith("attribute-profile-128-cache", StringComparison.Ordinal);
        if (mode.StartsWith("telemetry-receipt", StringComparison.Ordinal) || cache)
        {
            start.Environment["IOTSHARP_INGEST_TEST_ROOT"] = root;
            start.Environment["IOTSHARP_INGEST_TEST_ID"] = runId.ToString("N");
        }
        if (cache)
        {
            start.Environment["IOTSHARP_INGEST_CACHE_PARTITIONS"] = partitions.ToString(System.Globalization.CultureInfo.InvariantCulture);
            start.Environment["IOTSHARP_INGEST_CACHE_PHASE"] = resumeCache ? "restart" : "initial";
        }
        using var child = Process.Start(start) ?? throw new InvalidOperationException();
        var created = child.StartTime;
        log.WriteLine($"pid={child.Id} parent={Environment.ProcessId} start={created:O} {executable} --sonnetdb-ingestion {port} {mode}");
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(token);
            var stderr = child.StandardError.ReadToEndAsync(token);
            await child.WaitForExitAsync(token);
            var report = (await stdout + await stderr).Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase)
                .Replace(readOnly, "[redacted]", StringComparison.OrdinalIgnoreCase);
            log.WriteLine(report[..Math.Min(report.Length, 2400)]);
            Assert.Equal(0, child.ExitCode);
            if (cache)
            {
                var directory = new DirectoryInfo(Path.Combine(root, $"attribute-{runId:N}.watermarks"));
                Assert.True(directory.Exists && directory.LinkTarget == null && directory.Parent?.FullName == root);
                var lease = new FileInfo(Path.Combine(directory.FullName, "attribute-observation-v1.lock"));
                Assert.True(lease.Exists && lease.LinkTarget == null);
                using var exclusive = lease.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.True(exclusive.CanRead);
            }
        }
        finally
        {
            // 持有原始启动句柄，不按名称重新定位或终止其他任务的客户端。
            if (!child.HasExited && child.StartTime == created && ReferenceEquals(child.StartInfo, start))
            {
                child.Kill(entireProcessTree: true);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await child.WaitForExitAsync(stop.Token);
            }
        }
    }
}
