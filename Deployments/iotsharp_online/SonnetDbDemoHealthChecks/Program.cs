using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

const string checkName = "sonnetdb-storage";
string? credentialDirectory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
if (string.IsNullOrWhiteSpace(credentialDirectory))
{
    Console.Error.WriteLine("SonnetDB heartbeat credential directory is missing.");
    return 2;
}

Uri? pingUrl;
try
{
    string value = File.ReadAllText(Path.Combine(credentialDirectory, "ping-url")).Trim();
    if (!Uri.TryCreate(value, UriKind.Absolute, out pingUrl)
        || pingUrl.Scheme != Uri.UriSchemeHttps || pingUrl.AbsolutePath.TrimEnd('/').Length == 0
        || pingUrl.UserInfo.Length != 0 || pingUrl.Fragment.Length != 0)
    {
        Console.Error.WriteLine("SonnetDB heartbeat credential must contain a complete HTTPS ping URL.");
        return 2;
    }
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("SonnetDB heartbeat credential could not be read.");
    return 2;
}

using var publisherLog = new PublisherLog();
var services = new ServiceCollection();
services.AddLogging(logging => logging.AddProvider(publisherLog));
services.AddHealthChecks()
    .AddCheck<SonnetDbStorageCheck>(checkName)
    .AddHealthchecksIoPublisher(pingUrl, options => options.Name = "SonnetDB demo storage");
await using var provider = services.BuildServiceProvider();
HealthReport report = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync();
await provider.GetRequiredService<IHealthCheckPublisher>().PublishAsync(report, CancellationToken.None);

string? detail = report.Entries[checkName].Description;
if (publisherLog.DeliveryFailed)
{
    Console.Error.WriteLine($"SonnetDB heartbeat delivery failed ({detail}).");
    return 2;
}

if (report.Status != HealthStatus.Healthy)
{
    Console.Error.WriteLine($"SonnetDB failure signal accepted by Healthchecks.Cloud ({detail}).");
    return 1;
}

Console.WriteLine("SonnetDB heartbeat accepted by Healthchecks.Cloud (all storage checks healthy).");
return 0;

/// <summary>检查演示实例关系表预热、Segment 和 WAL 的就绪状态。</summary>
internal sealed class SonnetDbStorageCheck : IHealthCheck
{
    private static readonly string[] StorageChecks = ["relational_table_warmup", "segment_store_writable", "wal_writable"];

    /// <summary>读取有大小及时间限制的本机就绪响应，并报告缺失或未通过的检查。</summary>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(4),
            MaxResponseContentBufferSize = 65536
        };
        try
        {
            using var response = await client.GetAsync("http://127.0.0.1:35080/healthz/ready", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return HealthCheckResult.Unhealthy($"readiness endpoint returned HTTP {(int)response.StatusCode}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var entries = document.RootElement.GetProperty("entries");
            string[] failed = StorageChecks.Where(name => !entries.TryGetProperty(name, out var entry)
                || !entry.TryGetProperty("status", out var status) || !status.ValueEquals("Healthy")).ToArray();
            return failed.Length == 0
                ? HealthCheckResult.Healthy("all storage checks healthy")
                : HealthCheckResult.Unhealthy(string.Join(", ", failed));
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy($"readiness request failed ({error.GetType().Name})");
        }
    }
}

/// <summary>将发布组件的回执警告转换为 systemd 可识别的退出状态。</summary>
internal sealed class PublisherLog : ILoggerProvider, ILogger
{
    public bool DeliveryFailed { get; private set; }

    public ILogger CreateLogger(string categoryName) => categoryName == "HealthChecks.Publisher.HealthchecksIO.HealthchecksIoPublisher"
        ? this
        : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and < LogLevel.None;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            DeliveryFailed = true;
            Console.Error.WriteLine(formatter(state, exception));
        }
    }

    public void Dispose() { }
}
