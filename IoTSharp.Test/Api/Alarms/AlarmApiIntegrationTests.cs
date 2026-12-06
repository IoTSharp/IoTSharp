#nullable enable

using IoTSharp.Test;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Models;
using Xunit;

namespace IoTSharp.Test.Api.Alarms;

/// <summary>验证告警创建、列表、确认和清除 API 的最终状态。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class AlarmApiIntegrationTests
{
    private readonly AppFixture _fixture;

    /// <summary>验证 AlarmApiIntegrationTests 对应的测试场景。</summary>
    public AlarmApiIntegrationTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>验证 AlarmLifecycle_CreatesListsAcknowledgesAndClearsAlarm 对应的测试场景。</summary>
    [Fact(Timeout = 60000)]
    public async Task AlarmLifecycle_CreatesListsAcknowledgesAndClearsAlarm()
    {
        using var client = _fixture.CreateClient();
        await _fixture.AuthorizeClientAsync(client);
        var device = (await _fixture.CreateDeviceAsync(client, $"alarm-api-{Guid.NewGuid():N}")).Data!;
        var alarmType = $"profile-alarm-{Guid.NewGuid():N}";

        using var occurredResponse = await client.PostAsJsonAsync("/api/alarm/occurred", new CreateAlarmDto
        {
            OriginatorName = device.Id.ToString(),
            OriginatorType = OriginatorType.Device,
            AlarmType = alarmType,
            AlarmDetail = "profile alarm lifecycle",
            Serverity = ServerityLevel.Warning
        });
        var occurred = await ReadApiResultAsync<Alarm>(occurredResponse);
        Assert.Equal((int)ApiCode.Success, occurred.Code);

        var alarm = await FindAlarmAsync(client, alarmType);
        Assert.Equal(device.Id, alarm.OriginatorId);
        Assert.Equal(AlarmStatus.Active_UnAck, alarm.AlarmStatus);

        using var ackResponse = await client.PostAsJsonAsync("/api/alarm/ackAlarm", new AlarmStatusDto
        {
            Id = alarm.Id,
            AlarmStatus = alarm.AlarmStatus
        });
        var acknowledged = await ReadApiResultAsync<bool>(ackResponse);
        Assert.Equal((int)ApiCode.Success, acknowledged.Code);
        Assert.True(acknowledged.Data);

        var acknowledgedAlarm = await FindAlarmAsync(client, alarmType);
        Assert.Equal(AlarmStatus.Active_Ack, acknowledgedAlarm.AlarmStatus);

        using var clearResponse = await client.PostAsJsonAsync("/api/alarm/clearAlarm", new AlarmStatusDto
        {
            Id = alarm.Id,
            AlarmStatus = acknowledgedAlarm.AlarmStatus
        });
        var cleared = await ReadApiResultAsync<bool>(clearResponse);
        Assert.Equal((int)ApiCode.Success, cleared.Code);
        Assert.True(cleared.Data);

        var clearedAlarm = await FindAlarmAsync(client, alarmType);
        Assert.Equal(AlarmStatus.Cleared_Act, clearedAlarm.AlarmStatus);
        Assert.NotEqual(default, clearedAlarm.ClearDateTime);

        using var filteredResponse = await client.PostAsJsonAsync("/api/alarm/list", new
        {
            offset = 0,
            limit = 0,
            AlarmStatus = -1,
            Serverity = -1,
            OriginatorType = (int)OriginatorType.Device,
            OriginatorId = device.Id,
            StartDateTime = new[] { alarm.StartDateTime.AddMinutes(-1), alarm.StartDateTime.AddMinutes(1) },
            ClearDateTime = new[] { clearedAlarm.ClearDateTime.AddMinutes(-1), clearedAlarm.ClearDateTime.AddMinutes(1) }
        });
        var filtered = await ReadApiResultAsync<PagedData<AlarmDto>>(filteredResponse);
        Assert.Contains(filtered.Data!.rows, row => row.Id == alarm.Id);

        using var emptyFilterResponse = await client.PostAsJsonAsync("/api/alarm/list", new { });
        var emptyFilter = await ReadApiResultAsync<PagedData<AlarmDto>>(emptyFilterResponse);
        Assert.Contains(emptyFilter.Data!.rows, row => row.Id == alarm.Id);
    }

    /// <summary>封装 FindAlarmAsync 使用的测试辅助逻辑。</summary>
    private static async Task<AlarmDto> FindAlarmAsync(HttpClient client, string alarmType)
    {
        using var response = await client.PostAsJsonAsync("/api/alarm/list", new
        {
            offset = 0,
            limit = 20,
            AlarmStatus = -1,
            Serverity = -1,
            OriginatorType = -1,
            AlarmType = alarmType
        });
        var result = await ReadApiResultAsync<PagedData<AlarmDto>>(response);
        return Assert.Single(result.Data!.rows);
    }

    /// <summary>封装 ReadApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        var result = JsonSerializer.Deserialize<ApiResult<T>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(result);
        return result!;
    }
}
