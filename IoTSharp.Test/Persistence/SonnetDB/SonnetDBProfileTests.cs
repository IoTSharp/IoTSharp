using IoTSharp.Test;
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using IoTSharp.Contracts;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>集中验证 SonnetDBProfileTests 相关的测试行为。</summary>
public sealed class SonnetDBProfileTests
{
    /// <summary>验证 AppsettingsSonnetDB_EnablesAllSonnetDBBackends 对应的测试场景。</summary>
    [Fact]
    public void AppsettingsSonnetDB_EnablesAllSonnetDBBackends()
    {
        var root = LocateRepositoryRoot();
        var profilePath = Path.Combine(root, "appsettings.SonnetDB.json");

        Assert.True(File.Exists(profilePath), "appsettings.SonnetDB.json must exist so the Production compose profile can mount it as appsettings.Production.json.");

        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter());

        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(profilePath), options);

        Assert.NotNull(settings);
        Assert.Equal(DataBaseType.SonnetDB, settings!.DataBase);
        Assert.Equal(TelemetryStorage.SonnetDB, settings.TelemetryStorage);
        Assert.Equal(CachingUseIn.SonnetDB, settings.CachingUseIn);
        Assert.Equal(EventBusStore.InMemory, settings.EventBusStore);
        Assert.Equal(EventBusMQ.SonnetMQ, settings.EventBusMQ);
        Assert.Equal(EventBusFramework.SonnetMQ, settings.EventBus);
        using var configuration = JsonDocument.Parse(File.ReadAllText(profilePath));
        Assert.True(configuration.RootElement.GetProperty("Quartz").GetProperty("UseSonnetDB").GetBoolean());

        Assert.NotNull(settings.ConnectionStrings);
        Assert.Null(settings.JwtKey);
        Assert.StartsWith("Data Source=", settings.ConnectionStrings!["IoTSharp"], StringComparison.Ordinal);
        Assert.Contains("TelemetryData", settings.ConnectionStrings["TelemetryStorage"], StringComparison.Ordinal);
        Assert.StartsWith("Data Source=sonnetdb+http://", settings.ConnectionStrings["EventBusMQ"], StringComparison.Ordinal);
        Assert.StartsWith("sonnetdb://", settings.ConnectionStrings["BlobStorage"], StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Data Source=", settings.CachingUseSonnetDBConnectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("Password=", File.ReadAllText(profilePath), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>验证 DockerComposeSonnetDBProfile_IsParallelToDefaultCompose 对应的测试场景。</summary>
    [Fact]
    public void DockerComposeSonnetDBProfile_IsParallelToDefaultCompose()
    {
        var root = LocateRepositoryRoot();
        var defaultCompose = File.ReadAllText(Path.Combine(root, "docker-compose.yml"));
        var sonnetComposePath = Path.Combine(root, "docker-compose.sonnetdb.yml");

        Assert.Contains("pg_iotsharp_db:", defaultCompose, StringComparison.Ordinal);
        Assert.Contains("DataBase: PostgreSql", defaultCompose, StringComparison.Ordinal);
        Assert.Contains("appsettings.Development.json", defaultCompose, StringComparison.Ordinal);
        Assert.Contains("JwtKey: ${JWT_KEY:?JWT_KEY must be set}", defaultCompose, StringComparison.Ordinal);
        Assert.True(File.Exists(sonnetComposePath), "docker-compose.sonnetdb.yml must provide the rollback-friendly SonnetDB profile instead of changing the default stack.");

        var sonnetCompose = File.ReadAllText(sonnetComposePath);

        Assert.Contains("ASPNETCORE_ENVIRONMENT: Production", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("sonnetdb:", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__IoTSharp: Data Source=sonnetdb+http://sonnetdb:5080/iotsharp", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__TelemetryStorage: Data Source=sonnetdb+http://sonnetdb:5080/telemetry", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("CachingUseSonnetDBConnectionString: Data Source=sonnetdb+http://sonnetdb:5080/cache", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__EventBusMQ: Data Source=sonnetdb+http://sonnetdb:5080/events", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("EventBus: SonnetMQ", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("EventBusMQ: SonnetMQ", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("Quartz__UseSonnetDB: \"true\"", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("ConnectionStrings__BlobStorage: sonnetdb://blob", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("JwtKey: ${JWT_KEY:?JWT_KEY must be set}", sonnetCompose, StringComparison.Ordinal);
        Assert.Contains("appsettings.SonnetDB.json:/app/appsettings.Production.json:ro", sonnetCompose, StringComparison.Ordinal);
    }

    /// <summary>验证 LocateRepositoryRoot 对应的测试场景。</summary>
    private static string LocateRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        while (directory is not null)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (File.Exists(Path.Combine(directory.FullName, "IoTSharp.slnx"))
                && Directory.Exists(Path.Combine(directory.FullName, "IoTSharp")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the IoTSharp repository root.");
    }
}
