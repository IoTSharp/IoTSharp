#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

/// <summary>同设备同毫秒可能对应多个队列事件。核验每个字段的原始点序列，不把稀疏字段补齐成行。</summary>
public sealed class SonnetDbPhysicalPointTests
{
    private const string Marker = "__iotsharp_ingestion_key";
    private const string KeyPrefix = "sonnetmq:telemetry:iotsharp.services.datastream.telemetrydata:";
    private static readonly Guid Device = Guid.Parse("c38f7ef2-7a8a-4c26-8512-c48b4816ef73");
    private static readonly string Measurement = $"TelemetryData_{Device:N}";

    /// <summary>第一条和第三条才带温度，中间一条独有计数。所有字段按各自出现顺序比较。</summary>
    private static PlayloadData[] Messages()
    {
        PlayloadData Point(int offset, Dictionary<string, object> body) => new()
        {
            DeviceId = Device,
            ts = DateTime.UnixEpoch.AddMilliseconds(1234),
            IngestionKey = KeyPrefix + offset,
            MsgBody = body
        };
        return [
            Point(41, new() { ["temperature"] = 22.5, ["online"] = true }),
            Point(42, new() { ["samples"] = 9L, ["online"] = false }),
            Point(43, new() { ["temperature"] = 24.5, ["status"] = "active" })
        ];
    }

    /// <summary>完整匹配才可通过。只读接口缺失、未知结果、丢点或多点都不能当作匹配。</summary>
    [Theory]
    [InlineData("valid", true)]
    [InlineData("markers-only", true)]
    [InlineData("markers-only-reordered", false)]
    [InlineData("wrong-value", false)]
    [InlineData("wrong-time", false)]
    [InlineData("missing-marker", false)]
    [InlineData("duplicate-marker", false)]
    [InlineData("reordered-markers", false)]
    [InlineData("reordered-values", false)]
    [InlineData("missing-value", false)]
    [InlineData("extra-value", false)]
    [InlineData("missing-field", false)]
    [InlineData("wrong-type", false)]
    [InlineData("not-found", false)]
    [InlineData("unavailable", false)]
    public async Task VerifyPhysicalGroup_RequiresExactSequences(string scenario, bool expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var endpoint = new PointsEndpoint(scenario);
        using var client = new HttpClient(endpoint) { BaseAddress = new Uri("https://audit.invalid/") };
        var messages = Messages();
        if (scenario.StartsWith("markers-only", StringComparison.Ordinal))
            foreach (var message in messages)
                message.MsgBody = new() { ["QRPayDevice_Message"] = "" };
        bool verified = await SonnetDBStorage.VerifyPhysicalGroupAsync(
            client, "telemetry", Measurement, messages, deadline.Token);
        Assert.Equal(expected, verified);
        Assert.Equal(1, endpoint.Calls);
        Assert.True(endpoint.RequestMatched);
    }

    /// <summary>不能将不同设备、不同毫秒或重复摄取键误合并为同一组。</summary>
    [Theory]
    [InlineData("device")]
    [InlineData("timestamp")]
    [InlineData("key")]
    public async Task InvalidGroup_IsRejectedBeforeAnyRequest(string mismatch)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var endpoint = new PointsEndpoint("valid");
        using var client = new HttpClient(endpoint) { BaseAddress = new Uri("https://audit.invalid/") };
        var group = Messages();
        switch (mismatch)
        {
            case "device": group[2].DeviceId = Guid.NewGuid(); break;
            case "timestamp": group[2].ts = group[2].ts.AddMilliseconds(1); break;
            case "key": group[2].IngestionKey = group[0].IngestionKey; break;
        }
        Assert.False(await SonnetDBStorage.VerifyPhysicalGroupAsync(client, "telemetry", Measurement, group, deadline.Token));
        Assert.Equal(0, endpoint.Calls);
    }

    /// <summary>跨字段批次也必须核对完整键序列，第二批乱序时整组失败。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleFieldBatches_ConfirmAllMarkersAgain(bool swap)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var group = Messages();
        foreach (var item in group)
            item.MsgBody = Enumerable.Range(0, 16).ToDictionary(i => $"field{i}", i => (object)(long)i);
        using var endpoint = new PointsEndpoint(swap ? "wide-swapped" : "wide");
        using var client = new HttpClient(endpoint) { BaseAddress = new Uri("https://audit.invalid/") };
        Assert.Equal(!swap, await SonnetDBStorage.VerifyPhysicalGroupAsync(client, "telemetry", Measurement, group, deadline.Token));
        Assert.Equal(2, endpoint.Calls);
    }

    /// <summary>校验实际请求范围和字段顺序。失败响应故意不返回 JSON，确保不会被当作有效结果解析。</summary>
    private sealed class PointsEndpoint(string scenario) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool RequestMatched { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            if (scenario.StartsWith("wide", StringComparison.Ordinal))
            {
                var names = body.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).ToArray();
                Assert.Equal(Calls == 1 ? 16 : 2, names.Length);
                Assert.Equal(Marker, names[0]);
                var indices = Calls == 1 ? Enumerable.Range(0, 15) : Enumerable.Range(15, 1);
                Assert.Equal(indices.Select(i => $"field{i}"), names.Skip(1));
                var keys = new[] { KeyPrefix + 41, KeyPrefix + 42, KeyPrefix + 43 };
                if (Calls == 2 && scenario == "wide-swapped")
                    Array.Reverse(keys);
                var columns = new List<object> { new { name = Marker, type = "string", values = keys } };
                columns.AddRange(indices.Select(i => new { name = $"field{i}", type = "int64", values = new[] { i, i, i } }));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { timestamp = 1234, fields = columns }))
                };
            }
            bool markerOnly = scenario.StartsWith("markers-only", StringComparison.Ordinal);
            RequestMatched = request.Method == HttpMethod.Post
                && request.RequestUri!.PathAndQuery == $"/v1/db/telemetry/measurements/{Measurement}/points-at"
                && body.GetProperty("timestamp").GetInt64() == 1234
                && body.GetProperty("limit").GetInt32() == 3
                && body.GetProperty("fields").EnumerateArray().Select(item => item.GetString())
                    .SequenceEqual(markerOnly ? new[] { Marker } : new[] { Marker, "temperature", "online", "samples", "status" });
            if (scenario == "not-found")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (scenario == "unavailable")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            string[] markers = scenario switch
            {
                "missing-marker" => [KeyPrefix + 41, KeyPrefix + 43],
                "duplicate-marker" => [KeyPrefix + 41, KeyPrefix + 41, KeyPrefix + 43],
                "reordered-markers" or "markers-only-reordered" => [KeyPrefix + 42, KeyPrefix + 41, KeyPrefix + 43],
                _ => [KeyPrefix + 41, KeyPrefix + 42, KeyPrefix + 43]
            };
            double[] temperatures = scenario switch
            {
                "wrong-value" => [22.25, 24.5],
                "reordered-values" => [24.5, 22.5],
                "missing-value" => [22.5],
                "extra-value" => [22.5, 22.5, 24.5],
                _ => [22.5, 24.5]
            };
            var fields = new List<object>
            {
                new { name = Marker, type = "string", values = markers },
                new { name = "temperature", type = scenario == "wrong-type" ? "string" : "float64", values = temperatures },
                new { name = "online", type = "boolean", values = new[] { true, false } },
                new { name = "samples", type = "int64", values = new[] { 9L } }
            };
            if (scenario != "missing-field")
                fields.Add(new { name = "status", type = "string", values = new[] { "active" } });
            if (markerOnly)
                fields = [fields[0]];
            var response = JsonSerializer.Serialize(new { timestamp = scenario == "wrong-time" ? 1235 : 1234, fields });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
