#nullable enable

using IoTSharp.Test;

using System;
using System.Linq;
using IoTSharp.Contracts;
using Xunit;

namespace IoTSharp.Test.Contracts.Profiles;

/// <summary>集中验证 TestProfileContractTests 相关的测试行为。</summary>
public sealed class TestProfileContractTests
{
    /// <summary>封装 PostgreSqlInfluxRabbitMongoProfile_DescribesPlannedExternalStack 使用的测试辅助逻辑。</summary>
    [Fact]
    public void PostgreSqlInfluxRabbitMongoProfile_DescribesPlannedExternalStack()
    {
        var profile = new IoTSharpTestProfile
        {
            Name = "postgresql-influxdb-rabbitmq-mongodb",
            DataBase = DataBaseType.PostgreSql,
            TelemetryStorage = TelemetryStorage.InfluxDB,
            EventBus = EventBusFramework.CAP,
            EventBusStore = EventBusStore.MongoDB,
            EventBusMQ = EventBusMQ.RabbitMQ,
            MainConnectionString = "Host=postgres;Database=iotsharp",
            TelemetryConnectionString = "http://influxdb:8086/?org=iotsharp&bucket=iotsharp&token=test",
            EventBusStoreConnectionString = "mongodb://mongodb:27017/iotsharp-cap",
            EventBusMqConnectionString = "amqp://guest:guest@rabbitmq:5672"
        };

        var settings = profile.ToHostSettings();

        Assert.Equal("PostgreSql", settings["DataBase"]);
        Assert.Equal("InfluxDB", settings["TelemetryStorage"]);
        Assert.Equal("CAP", settings["EventBus"]);
        Assert.Equal("MongoDB", settings["EventBusStore"]);
        Assert.Equal("RabbitMQ", settings["EventBusMQ"]);
        Assert.Equal("mongodb://mongodb:27017/iotsharp-cap", settings["ConnectionStrings:EventBusStore"]);
        Assert.Equal("amqp://guest:guest@rabbitmq:5672", settings["ConnectionStrings:EventBusMQ"]);
        Assert.True(profile.SupportsExternalEventBus);
    }

    /// <summary>验证 CurrentAppSettingsModel_DoesNotYetExposeRedisOrSonnetDbAsCapPersistenceStore 对应的测试场景。</summary>
    [Fact]
    public void CurrentAppSettingsModel_DoesNotYetExposeRedisOrSonnetDbAsCapPersistenceStore()
    {
        var supportedStores = Enum.GetNames<EventBusStore>();

        Assert.Contains(nameof(EventBusStore.MongoDB), supportedStores);
        Assert.DoesNotContain("Redis", supportedStores);
        Assert.DoesNotContain("SonnetDB", supportedStores);
        Assert.Contains(nameof(EventBusMQ.RedisStreams), Enum.GetNames<EventBusMQ>());
    }
}
