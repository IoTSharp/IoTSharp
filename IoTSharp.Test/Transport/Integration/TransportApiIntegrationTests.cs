#nullable enable

using IoTSharp.Test;

using CoAP;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using MQTTnet;
using MQTTnet.Protocol;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Transport.Integration;

/// <summary>
/// 验证真实 HTTP、MQTT 和 CoAP 上报经过事件总线后，能够从前端使用的 API 读取到最终结果。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class TransportApiIntegrationTests
{
    private readonly AppFixture _fixture;

    /// <summary>验证 TransportApiIntegrationTests 对应的测试场景。</summary>
    public TransportApiIntegrationTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>验证 HttpTelemetry_CoversTypesHistoryDuplicateAndAllAggregates 对应的测试场景。</summary>
    [Fact(Timeout = 120000)]
    public async Task HttpTelemetry_CoversTypesHistoryDuplicateAndAllAggregates()
    {
        using var client = _fixture.CreateClient();
        await _fixture.AuthorizeClientAsync(client);
        var device = (await _fixture.CreateDeviceAsync(client, $"http-transport-{Guid.NewGuid():N}")).Data!;
        var token = await _fixture.GetDeviceAccessTokenAsync(client, device.Id);
        var begin = DateTime.UtcNow.AddMinutes(-2);
        var end = DateTime.UtcNow.AddMinutes(2);

        await PostTelemetryAsync(client, token, new Dictionary<string, object>
        {
            ["transportLong"] = 20L,
            ["transportDouble"] = 20.0,
            ["transportBoolean"] = true,
            ["transportString"] = "http-value",
            ["transportJson"] = new { source = "http", ordinal = 1 },
            ["transportDateTime"] = DateTime.UtcNow
        });
        await PostTelemetryAsync(client, token, new Dictionary<string, object>
        {
            ["transportLong"] = 30L,
            ["transportDouble"] = 30.0
        });
        await PostTelemetryAsync(client, token, new Dictionary<string, object>
        {
            ["transportLong"] = 40L,
            ["transportDouble"] = 40.0
        });
        // 重复投递必须仍然收敛到请求中的最终值。
        await PostTelemetryAsync(client, token, new Dictionary<string, object>
        {
            ["transportLong"] = 40L,
            ["transportDouble"] = 40.0
        });

        await WaitForAsync(
            () => GetApiResultAsync<List<TelemetryDataDto>>(client, $"/api/Devices/{device.Id}/TelemetryLatest/transportLong,transportDouble,transportBoolean,transportString,transportJson,transportDateTime"),
            result => HasValue(result.Data, "transportLong", 40)
                && HasValue(result.Data, "transportDouble", 40)
                && HasValue(result.Data, "transportBoolean", true)
                && HasValue(result.Data, "transportString", "http-value"),
            "HTTP telemetry latest values");

        var history = await WaitForAsync(
            () => GetApiResultAsync<List<TelemetryDataDto>>(client,
                $"/api/Devices/{device.Id}/TelemetryData/transportLong/{Encode(begin)}/{Encode(end)}"),
            result => result.Data?.Any(item => item.KeyName == "transportLong" && ToDouble(item.Value) == 40) == true,
            "HTTP telemetry history");
        Assert.Contains(history.Data!, item => item.KeyName == "transportLong" && ToDouble(item.Value) == 20);

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var aggregateType in new[]
        {
            Aggregate.Mean,
            Aggregate.Median,
            Aggregate.First,
            Aggregate.Last,
            Aggregate.Max,
            Aggregate.Min,
            Aggregate.Sum
        })
        {
            var expectedValues = CalculateExpectedAggregateValues(
                history.Data!, aggregateType);
            var aggregate = await WaitForAsync(
                () => PostApiResultAsync<List<TelemetryDataDto>>(client, $"/api/Devices/{device.Id}/TelemetryData", new TelemetryDataQueryDto
                {
                    keys = "transportLong",
                    begin = begin,
                    end = end,
                    every = TimeSpan.FromMinutes(1),
                    aggregate = aggregateType
                }),
                result => result.Data?.Any(item => item.KeyName == "transportLong") == true,
                $"HTTP telemetry {aggregateType} aggregate");
            Assert.Contains(aggregate.Data!, item => item.KeyName == "transportLong");
            Assert.True(
                aggregate.Data!.Any(item => expectedValues.Any(expected => Math.Abs(ToDouble(item.Value) - expected) < 0.001)),
                $"Aggregate {aggregateType} returned {string.Join(",", aggregate.Data.Select(item => item.Value))}. Expected candidates {string.Join(",", expectedValues)}. History {string.Join(",", history.Data!.Where(item => item.KeyName == "transportLong").Select(item => item.Value))}");
        }
    }

    /// <summary>验证 MqttTelemetryAndAttributes_AreConfirmedThroughSwaggerApis 对应的测试场景。</summary>
    [Fact(Timeout = 90000)]
    public async Task MqttTelemetryAndAttributes_AreConfirmedThroughSwaggerApis()
    {
        using var setup = _fixture.CreateClient();
        var device = (await _fixture.CreateDeviceAsync(setup, $"mqtt-transport-{Guid.NewGuid():N}")).Data!;
        var token = await _fixture.GetDeviceAccessTokenAsync(setup, device.Id);
        await _fixture.RestartApplicationForTestAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        using var mqtt = new MqttClientFactory().CreateMqttClient();
        var options = new MqttClientOptionsBuilder()
            .WithClientId($"iotsharp-transport-{Guid.NewGuid():N}")
            .WithTcpServer("127.0.0.1", _fixture.Profile!.MqttBrokerPort)
            .WithCredentials(token, string.Empty)
            .WithCleanSession()
            .Build();
        var connected = await mqtt.ConnectAsync(options, ct);
        Assert.Equal(MqttClientConnectResultCode.Success, connected.ResultCode);

        var telemetryKey = $"mqttTransport_{Guid.NewGuid():N}"[..24];
        var attributeKey = $"mqttAttribute_{Guid.NewGuid():N}"[..24];
        var telemetryValue = 73.25;
        var attributeValue = "mqtt-final";
        await PublishJsonAsync(mqtt, "devices/me/telemetry", new Dictionary<string, object>
        {
            [telemetryKey] = telemetryValue
        }, ct);
        await PublishJsonAsync(mqtt, "devices/me/telemetry", new Dictionary<string, object>
        {
            [telemetryKey] = telemetryValue
        }, ct);
        await PublishJsonAsync(mqtt, "devices/me/attributes", new Dictionary<string, object>
        {
            [attributeKey] = attributeValue
        }, ct);

        using var client = _fixture.CreateClient();
        await _fixture.AuthorizeClientAsync(client);
        await WaitForAsync(
            () => GetApiResultAsync<List<TelemetryDataDto>>(client, $"/api/Devices/{device.Id}/TelemetryLatest/{telemetryKey}"),
            result => result.Data?.Any(item => item.KeyName == telemetryKey && Math.Abs(ToDouble(item.Value) - telemetryValue) < 0.001) == true,
            "MQTT telemetry latest");
        await WaitForAsync(
            () => GetApiResultAsync<List<AttributeDataDto>>(client, $"/api/Devices/{device.Id}/AttributeLatest/{attributeKey}"),
            result => result.Data?.Any(item => item.KeyName == attributeKey && string.Equals(item.Value?.ToString(), attributeValue, StringComparison.Ordinal)) == true,
            "MQTT attribute latest");

        await mqtt.DisconnectAsync(cancellationToken: ct);
    }

    /// <summary>验证 CoapTelemetryAndAttributes_AreConfirmedThroughSwaggerApis 对应的测试场景。</summary>
    [Fact(Timeout = 90000)]
    public async Task CoapTelemetryAndAttributes_AreConfirmedThroughSwaggerApis()
    {
        using var setup = _fixture.CreateClient();
        var device = (await _fixture.CreateDeviceAsync(setup, $"coap-transport-{Guid.NewGuid():N}")).Data!;
        var token = await _fixture.GetDeviceAccessTokenAsync(setup, device.Id);
        var telemetryKey = $"coapTransport_{Guid.NewGuid():N}"[..24];
        var attributeKey = $"coapAttribute_{Guid.NewGuid():N}"[..24];

        var telemetry = new CoapClient(new Uri($"coap://127.0.0.1:{_fixture.Profile!.CoapPort}/devices/{Uri.EscapeDataString(device.Name)}/telemetry?access_token={Uri.EscapeDataString(token)}"));
        {
            telemetry.Timeout = 10000;
            var response = telemetry.Post(JsonSerializer.Serialize(new Dictionary<string, object> { [telemetryKey] = 64.5 }), MediaType.ApplicationJson);
            Assert.Equal(StatusCode.Changed, response.StatusCode);
        }
        var attributes = new CoapClient(new Uri($"coap://127.0.0.1:{_fixture.Profile!.CoapPort}/devices/{Uri.EscapeDataString(device.Name)}/attributes?access_token={Uri.EscapeDataString(token)}"));
        {
            attributes.Timeout = 10000;
            var response = attributes.Post(JsonSerializer.Serialize(new Dictionary<string, object> { [attributeKey] = "coap-final" }), MediaType.ApplicationJson);
            Assert.Equal(StatusCode.Changed, response.StatusCode);
        }

        using var client = _fixture.CreateClient();
        await _fixture.AuthorizeClientAsync(client);
        await WaitForAsync(
            () => GetApiResultAsync<List<TelemetryDataDto>>(client, $"/api/Devices/{device.Id}/TelemetryLatest/{telemetryKey}"),
            result => result.Data?.Any(item => item.KeyName == telemetryKey && Math.Abs(ToDouble(item.Value) - 64.5) < 0.001) == true,
            "CoAP telemetry latest");
        await WaitForAsync(
            () => GetApiResultAsync<List<AttributeDataDto>>(client, $"/api/Devices/{device.Id}/AttributeLatest/{attributeKey}"),
            result => result.Data?.Any(item => item.KeyName == attributeKey && string.Equals(item.Value?.ToString(), "coap-final", StringComparison.Ordinal)) == true,
            "CoAP attribute latest");
    }

    /// <summary>封装 PostTelemetryAsync 使用的测试辅助逻辑。</summary>
    private static async Task PostTelemetryAsync(HttpClient client, string token, Dictionary<string, object> payload)
    {
        using var response = await client.PostAsJsonAsync($"/api/Devices/{token}/Telemetry", payload);
        var result = await ReadApiResultAsync<JsonElement>(response);
        Assert.Equal((int)ApiCode.Success, result.Code);
    }

    /// <summary>封装 PublishJsonAsync 使用的测试辅助逻辑。</summary>
    private static async Task PublishJsonAsync(IMqttClient mqtt, string topic, object payload, CancellationToken cancellationToken)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.SerializeToUtf8Bytes(payload))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();
        var result = await mqtt.PublishAsync(message, cancellationToken);
        Assert.True(result.IsSuccess, result.ReasonString);
    }

    /// <summary>封装 GetApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> GetApiResultAsync<T>(HttpClient client, string uri)
    {
        using var response = await client.GetAsync(uri);
        return await ReadApiResultAsync<T>(response);
    }

    /// <summary>封装 PostApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> PostApiResultAsync<T>(HttpClient client, string uri, object body)
    {
        using var response = await client.PostAsJsonAsync(uri, body);
        return await ReadApiResultAsync<T>(response);
    }

    /// <summary>封装 ReadApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        var result = JsonSerializer.Deserialize<ApiResult<T>>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(result);
        Assert.Equal((int)ApiCode.Success, result!.Code);
        return result;
    }

    /// <summary>封装 WaitForAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> WaitForAsync<T>(
        Func<Task<ApiResult<T>>> action,
        Func<ApiResult<T>, bool> predicate,
        string description)
    {
        ApiResult<T>? last = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        for (var attempt = 0; attempt < 60; attempt++)
        {
            timeout.Token.ThrowIfCancellationRequested();
            last = await action();
            // 根据当前测试条件选择对应的验证路径。
            if (predicate(last))
            {
                return last;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
        }

        Assert.Fail($"Timed out waiting for {description}. Last code={last?.Code}, message={last?.Msg}");
        throw new InvalidOperationException(description);
    }

    /// <summary>验证 HasValue 对应的测试场景。</summary>
    private static bool HasValue(IReadOnlyCollection<TelemetryDataDto>? items, string key, object expected)
    {
        return items?.Any(item => item.KeyName == key && ValueEquals(item.Value, expected)) == true;
    }

    /// <summary>验证 ValueEquals 对应的测试场景。</summary>
    private static bool ValueEquals(object? value, object expected)
    {
        // 根据当前测试条件选择对应的验证路径。
        if (expected is bool boolean)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (value is JsonElement element && (element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False))
            {
                return element.GetBoolean() == boolean;
            }

            return value is bool actual && actual == boolean;
        }

        // 根据当前测试条件选择对应的验证路径。
        if (expected is string text)
        {
            return string.Equals(value?.ToString(), text, StringComparison.Ordinal);
        }

        return Math.Abs(ToDouble(value) - Convert.ToDouble(expected, CultureInfo.InvariantCulture)) < 0.001;
    }

    /// <summary>封装 ToDouble 使用的测试辅助逻辑。</summary>
    private static double ToDouble(object? value)
    {
        // 根据当前测试条件选择对应的验证路径。
        if (value is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.String
                ? double.Parse(element.GetString()!, CultureInfo.InvariantCulture)
                : element.GetDouble();
        }

        return Convert.ToDouble(value, CultureInfo.InvariantCulture);
    }

    /// <summary>封装 CalculateExpectedAggregateValues 使用的测试辅助逻辑。</summary>
    private static IReadOnlyCollection<double> CalculateExpectedAggregateValues(
        IReadOnlyCollection<TelemetryDataDto> history,
        Aggregate aggregate)
    {
        var valuesByTime = history
            .Where(item => item.KeyName == "transportLong")
            .OrderBy(item => item.DateTime)
            .Select(item => ToDouble(item.Value))
            .ToArray();
        var expected = new HashSet<double>();

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        for (var start = 0; start < valuesByTime.Length; start++)
        {
            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            for (var end = start + 1; end <= valuesByTime.Length; end++)
            {
                var values = valuesByTime[start..end];
                var ordered = values.OrderBy(value => value).ToArray();
                expected.Add(aggregate switch
                {
                    Aggregate.Mean => values.Average(),
                    Aggregate.Median => ordered[(ordered.Length - 1) / 2],
                    Aggregate.First => values[0],
                    Aggregate.Last => values[^1],
                    Aggregate.Max => values.Max(),
                    Aggregate.Min => values.Min(),
                    Aggregate.Sum => values.Sum(),
                    _ => throw new ArgumentOutOfRangeException(nameof(aggregate), aggregate, null)
                });

                // 根据当前测试条件选择对应的验证路径。
                if (aggregate == Aggregate.Median && ordered.Length % 2 == 0)
                {
                    expected.Add(ordered[ordered.Length / 2]);
                    expected.Add((ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2);
                }
            }
        }

        return expected;
    }

    /// <summary>封装 ToString 使用的测试辅助逻辑。</summary>
    private static string Encode(DateTime value) => Uri.EscapeDataString(value.ToString("O", CultureInfo.InvariantCulture));
}
