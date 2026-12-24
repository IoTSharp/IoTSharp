#nullable enable

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>验证执行端令牌查找失败的状态合同与凭据脱敏。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class TokenErrorRedactionTests(AppFixture fixture)
{
    [Theory(Timeout = 30000)]
    [InlineData("POST", "Devices/{0}/Rpc/probe", HttpStatusCode.Unauthorized)]
    [InlineData("POST", "Devices/{0}/Telemetry", HttpStatusCode.OK)]
    [InlineData("GET", "Devices/{0}/Attributes/AnySide", HttpStatusCode.OK)]
    [InlineData("POST", "Devices/{0}/Attributes", HttpStatusCode.OK)]
    [InlineData("POST", "Devices/{0}/Alarm", HttpStatusCode.OK)]
    [InlineData("POST", "Devices/{0}/PushDataToMap/json", HttpStatusCode.NotFound)]
    [InlineData("POST", "Devices/{0}/PushDataToRuleChains/json", HttpStatusCode.NotFound)]
    [InlineData("POST", "Edge/{0}/Register", HttpStatusCode.OK)]
    [InlineData("POST", "Edge/{0}/Heartbeat", HttpStatusCode.OK)]
    [InlineData("POST", "Edge/{0}/Capabilities", HttpStatusCode.OK)]
    [InlineData("GET", "Edge/{0}/CollectionConfig", HttpStatusCode.OK)]
    [InlineData("GET", "Edge/{0}/CollectionConfig/Pull", HttpStatusCode.OK)]
    public async Task InvalidToken_IsNotEchoed(string verb, string route, HttpStatusCode status)
    {
        var token = $"invalid-{Guid.NewGuid():N}";
        using var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(verb), $"/api/{string.Format(route, token)}");
        if (request.Method == HttpMethod.Post)
        {
            request.Content = route.EndsWith("/Alarm", StringComparison.Ordinal)
                ? JsonContent.Create(new DeviceAlarmDto { OriginatorName = "test-device", AlarmType = "test" })
                : JsonContent.Create(new { runtimeType = "gateway" });
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cancellation = timeout.Token;
        using var response = await client.SendAsync(request, cancellation);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(cancellation);
        Assert.False(body.Contains(token, StringComparison.OrdinalIgnoreCase), "The error response exposed the credential.");
        if (status == HttpStatusCode.Unauthorized)
            return;
        var result = await response.Content.ReadFromJsonAsync<ApiResult>(cancellation);
        Assert.Equal((int)ApiCode.NotFoundDevice, result!.Code);
    }
}
