#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using Testcontainers.SonnetDB;
using Testcontainers.InfluxDb;
using Testcontainers.Kafka;
using Testcontainers.MySql;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit;

namespace IoTSharp.Test;

/// <summary>可供通用 AppFixture 选择的 provider 组合。</summary>
public sealed record AppFixtureProfileDefinition(string Name, Func<AppFixture, Task> InitializeAsync);

/// <summary>集中维护测试 provider profile，测试类不感知具体组件。</summary>
public static class AppFixtureProfileCatalog
{
    public const string DefaultProfileName = "sqlite-influxdb-redis-rabbitmq-cap";
    public const string SonnetDbProfileName = "sonnetdb-container";

    private const string InfluxOrganization = "iotsharp";
    private const string InfluxBucket = "iotsharp-test";
    private const string InfluxToken = "iotsharp-test-token-change-me";
    private const string SonnetDbAdminToken = "iotsharp_sonnetdb_test_token_change_me";
    private const string SonnetDbDefaultImage = "iotsharp/sonnetdb:5.2.0";

    private static readonly IReadOnlyDictionary<string, AppFixtureProfileDefinition> Profiles =
        new Dictionary<string, AppFixtureProfileDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["postgresql-timescale-redis-rabbitmq-cap"] = new("postgresql-timescale-redis-rabbitmq-cap", InitializePostgreSqlTimescaleRedisRabbitAsync),
            ["sqlite-influxdb-redis-rabbitmq-cap"] = new("sqlite-influxdb-redis-rabbitmq-cap", InitializeSqliteInfluxRedisRabbitAsync),
            ["mysql-influxdb-inmemory-cap"] = new("mysql-influxdb-inmemory-cap", InitializeMySqlInfluxInMemoryAsync),
            ["postgresql-timescale-redis-kafka-cap"] = new("postgresql-timescale-redis-kafka-cap", InitializePostgreSqlTimescaleRedisKafkaAsync),
            ["sonnetdb-container"] = new("sonnetdb-container", InitializeSonnetDbAsync)
        };

    public static IReadOnlyCollection<string> SupportedProfiles => new List<string>(Profiles.Keys);

    /// <summary>封装 Get 使用的测试辅助逻辑。</summary>
    public static AppFixtureProfileDefinition Get(string name)
        => Profiles.TryGetValue(name, out var profile)
            ? profile
            : throw new InvalidOperationException($"Unknown provider profile '{name}'. Supported values are {string.Join(", ", Profiles.Keys)}.");

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    private static async Task InitializePostgreSqlTimescaleRedisRabbitAsync(AppFixture fixture)
    {
        var postgres = new PostgreSqlBuilder("timescale/timescaledb-ha:pg17").Build();
        var redis = new RedisBuilder("redis:7.4").Build();
        var rabbit = new RabbitMqBuilder("rabbitmq:4-management").Build();
        await fixture.StartContainerAsync(postgres);
        await fixture.StartContainerAsync(redis);
        await fixture.StartContainerAsync(rabbit);
        var connectionString = postgres.GetConnectionString();
        await fixture.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "postgresql-timescale-redis-rabbitmq-cap",
            DataBase = DataBaseType.PostgreSql,
            TelemetryStorage = TelemetryStorage.TimescaleDB,
            EventBus = EventBusFramework.CAP,
            EventBusStore = EventBusStore.PostgreSql,
            EventBusMQ = EventBusMQ.RabbitMQ,
            CachingUseIn = CachingUseIn.Redis,
            MainConnectionString = connectionString,
            TelemetryConnectionString = connectionString,
            EventBusStoreConnectionString = connectionString,
            EventBusMqConnectionString = rabbit.GetConnectionString(),
            CachingUseRedisHosts = redis.GetConnectionString()
        });
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    private static async Task InitializeSqliteInfluxRedisRabbitAsync(AppFixture fixture)
    {
        var dataDirectory = fixture.CreateDataDirectory();
        var influx = new InfluxDbBuilder("influxdb:2.7").WithOrganization(InfluxOrganization).WithBucket(InfluxBucket).WithAdminToken(InfluxToken).Build();
        var redis = new RedisBuilder("redis:7.4").Build();
        var rabbit = new RabbitMqBuilder("rabbitmq:4-management").Build();
        await fixture.StartContainerAsync(influx);
        await fixture.StartContainerAsync(redis);
        await fixture.StartContainerAsync(rabbit);
        await fixture.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "sqlite-influxdb-redis-rabbitmq-cap",
            DataBase = DataBaseType.Sqlite,
            TelemetryStorage = TelemetryStorage.InfluxDB,
            EventBus = EventBusFramework.CAP,
            EventBusStore = EventBusStore.InMemory,
            EventBusMQ = EventBusMQ.RabbitMQ,
            CachingUseIn = CachingUseIn.Redis,
            MainConnectionString = $"Data Source={Path.Combine(dataDirectory, "IoTSharp.db")}",
            TelemetryConnectionString = $"{NormalizeInfluxAddress(influx.GetAddress())}/?org={InfluxOrganization}&bucket={InfluxBucket}&token={InfluxToken}",
            EventBusMqConnectionString = rabbit.GetConnectionString(),
            CachingUseRedisHosts = redis.GetConnectionString(),
            BlobStorageConnectionString = $"disk://path={Path.Combine(dataDirectory, "BlobStorage")}"
        });
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    private static async Task InitializeMySqlInfluxInMemoryAsync(AppFixture fixture)
    {
        var mysql = new MySqlBuilder("mysql:8.4").Build();
        var influx = new InfluxDbBuilder("influxdb:2.7").WithOrganization(InfluxOrganization).WithBucket(InfluxBucket).WithAdminToken(InfluxToken).Build();
        await fixture.StartContainerAsync(mysql);
        await fixture.StartContainerAsync(influx);
        var connectionString = mysql.GetConnectionString();
        await fixture.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "mysql-influxdb-inmemory-cap",
            DataBase = DataBaseType.MySql,
            TelemetryStorage = TelemetryStorage.InfluxDB,
            EventBus = EventBusFramework.CAP,
            EventBusStore = EventBusStore.MySql,
            EventBusMQ = EventBusMQ.InMemory,
            CachingUseIn = CachingUseIn.InMemory,
            MainConnectionString = connectionString,
            TelemetryConnectionString = $"{NormalizeInfluxAddress(influx.GetAddress())}/?org={InfluxOrganization}&bucket={InfluxBucket}&token={InfluxToken}",
            EventBusStoreConnectionString = connectionString
        });
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    private static async Task InitializePostgreSqlTimescaleRedisKafkaAsync(AppFixture fixture)
    {
        var postgres = new PostgreSqlBuilder("timescale/timescaledb-ha:pg17").Build();
        var redis = new RedisBuilder("redis:7.4").Build();
        var kafka = new KafkaBuilder("confluentinc/cp-kafka:7.7.1").Build();
        await fixture.StartContainerAsync(postgres);
        await fixture.StartContainerAsync(redis);
        await fixture.StartContainerAsync(kafka);
        var connectionString = postgres.GetConnectionString();
        await fixture.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "postgresql-timescale-redis-kafka-cap",
            DataBase = DataBaseType.PostgreSql,
            TelemetryStorage = TelemetryStorage.TimescaleDB,
            EventBus = EventBusFramework.CAP,
            EventBusStore = EventBusStore.PostgreSql,
            EventBusMQ = EventBusMQ.Kafka,
            CachingUseIn = CachingUseIn.Redis,
            MainConnectionString = connectionString,
            TelemetryConnectionString = connectionString,
            EventBusStoreConnectionString = connectionString,
            EventBusMqConnectionString = new Uri(kafka.GetBootstrapAddress()).Authority,
            CachingUseRedisHosts = redis.GetConnectionString()
        });
    }

    /// <summary>封装 NormalizeInfluxAddress 使用的测试辅助逻辑。</summary>
    private static string NormalizeInfluxAddress(string address)
        => address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? address.TrimEnd('/')
            : $"http://{address.TrimEnd('/')}";

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    private static async Task InitializeSonnetDbAsync(AppFixture fixture)
    {
        var image = Environment.GetEnvironmentVariable("SONNETDB_TEST_IMAGE");
        image = string.IsNullOrWhiteSpace(image) ? SonnetDbDefaultImage : image.Trim();
        var sonnetDb = new SonnetDbBuilder(image)
            .WithAdminToken(SonnetDbAdminToken)
            .WithDatabase("iotsharp")
            .Build();
        await fixture.StartContainerAsync(sonnetDb);

        var main = sonnetDb.GetConnectionString("iotsharp");
        var telemetry = $"{sonnetDb.GetConnectionString("telemetry")};Measurement=TelemetryData;AutoCreate=true";
        var events = sonnetDb.GetConnectionString("events");
        var cache = sonnetDb.GetConnectionString("cache");
        var objects = sonnetDb.GetConnectionString("objects");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var mqttPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        const int coapPort = 15683;

        await fixture.InitializeProfileAsync(new IoTSharpTestProfile
        {
            Name = "sonnetdb-container",
            DataBase = DataBaseType.SonnetDB,
            TelemetryStorage = TelemetryStorage.SonnetDB,
            EventBus = EventBusFramework.SonnetMQ,
            EventBusStore = EventBusStore.InMemory,
            EventBusMQ = EventBusMQ.SonnetMQ,
            CachingUseIn = CachingUseIn.SonnetDB,
            PersistQuartzJobs = true,
            MqttBrokerPort = mqttPort,
            CoapPort = coapPort,
            MainConnectionString = main,
            TelemetryConnectionString = telemetry,
            EventBusMqConnectionString = events,
            CachingUseSonnetDBConnectionString = cache,
            BlobStorageConnectionString = "sonnetdb://blob?bucket=iotsharp-blob-storage&connectionString=" + Uri.EscapeDataString(objects)
        });
    }
}

/// <summary>仅在指定通用 AppFixture profile 下运行测试。</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AppFixtureProfileFactAttribute : FactAttribute
{
    /// <summary>验证 AppFixtureProfileFactAttribute 对应的测试场景。</summary>
    public AppFixtureProfileFactAttribute(string profileName)
    {
        var selected = Environment.GetEnvironmentVariable(AppFixture.ProfileEnvironmentVariable);
        // 根据当前测试条件选择对应的验证路径。
        if (!string.Equals(selected, profileName, StringComparison.OrdinalIgnoreCase))
        {
            Skip = $"Set {AppFixture.ProfileEnvironmentVariable}={profileName} to run this profile-specific test.";
        }
    }
}
