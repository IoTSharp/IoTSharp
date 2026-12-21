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
    private async Task RunIsolatedAsync(string mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(145));
        var root = Directory.CreateTempSubdirectory("iotsharp-ingest-contract-");
        var secret = Guid.NewGuid().ToString("N");
        var readOnly = Guid.NewGuid().ToString("N");
        try
        {
            await using var app = global::SonnetDB.Program.BuildApp([
                "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
                "--Kestrel:Endpoints:Http:Url=http://127.0.0.1:0",
                "--SonnetDBServer:DataRoot", Path.Combine(root.FullName, "db"),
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
                await RunClientAsync(address.Port, secret, readOnly, mode, root.FullName, runId, deadline.Token);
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

    /// <summary>固定使用同一工作区、同一配置的独立客户端。凭据仅在子进程环境传递。</summary>
    private async Task RunClientAsync(int port, string secret, string readOnly, string mode, string root, Guid runId, CancellationToken token)
    {
        var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tools",
            "IoTSharp.Benchmarks", "bin", configuration, "net10.0", OperatingSystem.IsWindows() ? "IoTSharp.Benchmarks.exe" : "IoTSharp.Benchmarks"));
        Assert.True(File.Exists(executable), "请先使用同一配置构建 tools/IoTSharp.Benchmarks。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "--sonnetdb-ingestion", port.ToString(System.Globalization.CultureInfo.InvariantCulture), mode }
        };
        start.Environment["IOTSHARP_INGEST_TEST_TOKEN"] = secret;
        start.Environment["IOTSHARP_INGEST_TEST_READER"] = readOnly;
        if (mode.StartsWith("telemetry-receipt", StringComparison.Ordinal))
        {
            start.Environment["IOTSHARP_INGEST_TEST_ROOT"] = root;
            start.Environment["IOTSHARP_INGEST_TEST_ID"] = runId.ToString("N");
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
