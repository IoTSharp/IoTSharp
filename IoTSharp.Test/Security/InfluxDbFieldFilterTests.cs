using System;
using System.Linq;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Security;

/// <summary>查询中的字段和桶名称始终是字面量。</summary>
public sealed class InfluxDbFieldFilterTests
{
    [Theory]
    [InlineData("气温", "气温")]
    [InlineData("cost$", "cost\\x24")]
    [InlineData("a${unit}", "a\\x24{unit}")]
    [InlineData("\\${unit}", "\\\\\\x24{unit}")]
    [InlineData("\"\r\n", "\\\"\\r\\n")]
    public void FluxStringsEncodeSpecialCharacters(string value, string encoded)
        => Assert.Equal($"\"{encoded}\"", InfluxDBStorage.FluxString(value));

    [Fact]
    public void FilterPreservesCaseAndDeduplicatesLiteralKeys()
    {
        Assert.Equal("false", InfluxDBStorage.BuildFieldFilter(" ; , "));
        Assert.Equal("r[\"_field\"] == \"T\" or r[\"_field\"] == \"t\\x24{unit}\" or r[\"_field\"] == \"t\"",
            InfluxDBStorage.BuildFieldFilter("T,t${unit};t,t${unit}"));
    }
}

/// <summary>用 InfluxDB 2.x 核对最新值、历史值和聚合查询均能原样找回包含美元符的遥测键。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class InfluxDbLiteralQueryTests(AppFixture fixture)
{
    [Fact(Timeout = 30000)]
    public async Task LatestAndHistorySelectOnlyTheRequestedDeviceAndLiteralField()
    {
        if (fixture.Profile?.TelemetryStorage != TelemetryStorage.InfluxDB) return;
        using var scope = fixture.Services.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IStorage>();
        // 容器和宿主存在时钟差，使用已完整结束的时间窗口。
        var now = DateTime.UtcNow.AddMinutes(-5);
        const string key = "price${unit}";
        var device = Guid.NewGuid();
        var first = await storage.StoreTelemetryAsync(new PlayloadData
        {
            DeviceId = device, ts = now, MsgBody = new() { [key] = 42.0, ["price"] = 8.0 }
        });
        var other = await storage.StoreTelemetryAsync(new PlayloadData
        {
            DeviceId = Guid.NewGuid(), ts = now, MsgBody = new() { [key] = 99.0 }
        });
        Assert.True(first.result && other.result);
        var unfiltered = await storage.GetTelemetryLatest(device);
        Assert.Contains(key, unfiltered.Select(point => point.KeyName));
        var latest = Assert.Single(await storage.GetTelemetryLatest(device, key));
        var history = Assert.Single(await storage.LoadTelemetryAsync(device, key, now.AddMinutes(-1),
            now.AddMinutes(1), TimeSpan.Zero, Aggregate.None));
        var aggregate = Assert.Single(await storage.LoadTelemetryAsync(device, key, now.AddMinutes(-1),
            now.AddMinutes(1), TimeSpan.FromMinutes(1), Aggregate.Mean));
        Assert.Equal(key, latest.KeyName);
        Assert.Equal(key, history.KeyName);
        Assert.Equal(42.0, Convert.ToDouble(latest.Value));
        Assert.Equal(42.0, Convert.ToDouble(history.Value));
        Assert.Equal(key, aggregate.KeyName);
        Assert.Equal(42.0, Convert.ToDouble(aggregate.Value));
        var selected = await storage.GetTelemetryLatest(device, $"price,{key}");
        Assert.Equal(new[] { "price", key }, selected.Select(p => p.KeyName).OrderBy(k => k, StringComparer.Ordinal));
        var plain = Assert.Single(await storage.GetTelemetryLatest(device, "price"));
        Assert.Equal(8.0, Convert.ToDouble(plain.Value));
        Assert.Empty(await storage.GetTelemetryLatest(device, "missing${unit}"));
    }
}
