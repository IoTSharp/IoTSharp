using System;
using System.Collections.Generic;
using System.Text.Json;
using IoTSharp.Controllers;
using IoTSharp.Services.Integrations;
using Xunit;

namespace IoTSharp.Test.Api.Integrations;

public class ListVersionTests
{
    [Fact]
    public void CountsOnlyCurrentUniqueLaneReportsAndNeverExposesIdentities()
    {
        var now = new DateTimeOffset(2026,12,25,12,30,0,TimeSpan.Zero);
        IntegrationDeviceLatest Device(string id, object value, int age = 0) =>
            new(Guid.NewGuid(), new() { ["Id"] = id }, new()
            {
                ["cpuheadinfo"] = new(value, now.UtcDateTime.AddSeconds(-age)),
                ["obuheadinfo"] = new(2026122520L, now.UtcDateTime),
                ["version"] = new("not-a-list", now.UtcDateTime)
            });
        var json = ListVersionsController.Aggregate([
            Device("6501001E01","2026122519"), Device("6501001X01","2026122518",181),
            Device("6501001X02","2026023012"), Device("6501001X03","2026122521"),
            Device("6501001E02","2026122520"), Device("6501001E02","2026122520"),
            Device("not-a-lane","2026122520")], now);
        Assert.DoesNotContain("6501001", json);
        Assert.DoesNotContain("not-a-list", json);
        var data = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(4, data.GetProperty("lanes").GetInt32());
        Assert.Equal(1, data.GetProperty("duplicate").GetInt32());
        var cpu = data.GetProperty("cpu");
        Assert.Equal(1, cpu.GetProperty("stale").GetInt32());
        Assert.Equal(2, cpu.GetProperty("invalid").GetInt32());
        Assert.Equal(1, cpu.GetProperty("versions").GetProperty("2026122519").GetInt32());
        Assert.Equal(4, data.GetProperty("obu").GetProperty("versions").GetProperty("2026122520").GetInt32());
    }
}
