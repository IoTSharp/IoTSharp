#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Services;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class SonnetDbTelemetryAuditTests
{
    private const string Topic = "iotsharp.services.datastream.telemetrydata";
    private const string Secret = "private-test-credential";

    private static string? Settings(string key) => key switch
    {
        "IOTSHARP_AUDIT_ENDPOINT" => "https://audit.invalid",
        "IOTSHARP_AUDIT_GROUP" => "group",
        "IOTSHARP_AUDIT_TOKEN" => Secret,
        "IOTSHARP_AUDIT_MQ_DATABASE" => "queue",
        "IOTSHARP_AUDIT_TS_DATABASE" => "points",
        "IOTSHARP_AUDIT_CONTROL_DATABASE" => "platform",
        _ => null
    };

    /// <summary>覆盖只读成功、游标变化、缺点、截断、凭据泄露和绑定，所有请求均由内存端点接收。</summary>
    [Theory]
    [InlineData("ok", 0, 2, "complete", "NONE")]
    [InlineData("suffix", 0, 2, "complete", "NONE")]
    [InlineData("gap", 1, 0, "browse", "UNKNOWN")]
    [InlineData("cursor", 1, 0, "stats", "UNKNOWN")]
    [InlineData("moved", 1, 2, "recheck", "NONE")]
    [InlineData("binding", 1, 2, "complete", "PRESENT")]
    [InlineData("truncated", 1, 1, "points", "NONE")]
    [InlineData("wrong", 1, 1, "complete", "NONE")]
    [InlineData("redirect", 1, 0, "stats", "UNKNOWN")]
    public async Task ChecksExactWindowWithoutConsuming(string mode, int exit, int matched, string stage, string bindings)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new StringWriter();
        using var endpoint = new MockEndpoint(mode);
        int result = await TelemetryAudit.RunAsync(["--audit-telemetry", "41", "2"], output, Settings, limit.Token, endpoint);
        Assert.Equal(exit, result);
        var text = output.ToString();
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(endpoint.Device.ToString(), text);
        Assert.DoesNotContain("temperature", text);
        using var receipt = JsonDocument.Parse(text);
        var root = receipt.RootElement;
        Assert.Equal(matched, root.GetProperty("matchedPrefix").GetInt32());
        Assert.Equal(stage, root.GetProperty("stage").GetString());
        Assert.Equal(bindings, root.GetProperty("currentBindings").GetString());
        Assert.Equal("UNKNOWN", root.GetProperty("historicalRuleEffects").GetString());
        Assert.True(endpoint.ReadOnly);
        if (mode is "ok" or "suffix")
            Assert.Equal(7, endpoint.Calls);
    }

    /// <summary>获取积压量只需要 MQ 读权限，缺少消费组或指向已裁剪消息时不能给出追平结论。</summary>
    [Theory]
    [InlineData("ok", 0)]
    [InlineData("trimmed", 1)]
    [InlineData("no-group", 1)]
    public async Task StatsOnly_ChecksRetentionAndDoesNotBrowse(string mode, int expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new StringWriter();
        using var endpoint = new MockEndpoint(mode);
        int result = await TelemetryAudit.RunAsync(["--audit-telemetry", "stats"], output,
            key => key is "IOTSHARP_AUDIT_TS_DATABASE" or "IOTSHARP_AUDIT_CONTROL_DATABASE" ? null : Settings(key),
            limit.Token, endpoint);
        Assert.Equal(expected, result);
        Assert.Equal(1, endpoint.Calls);
        using var receipt = JsonDocument.Parse(output.ToString());
        if (result == 0)
            Assert.Equal(7, receipt.RootElement.GetProperty("backlog").GetInt64());
        else
            Assert.False(receipt.RootElement.TryGetProperty("backlog", out _));
    }

    /// <summary>中间缺点或值冲突后继续只读检查摄取键，不能把连续匹配范围延长到后缀。</summary>
    [Theory]
    [InlineData("hole", 0, 2, 1, 42L)]
    [InlineData("absent", 1, 1, 0, null)]
    [InlineData("wrong", 1, 1, 1, 42L)]
    public async Task ChecksSuffixEvenWhenPrefixIsShort(string mode, int prefix, int scanned, int found, long? first)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new StringWriter();
        using var endpoint = new MockEndpoint(mode);
        int result = await TelemetryAudit.RunAsync(["--audit-telemetry", "41", "2", "--check-suffix"], output,
            Settings, deadline.Token, endpoint);
        using var response = JsonDocument.Parse(output.ToString());
        var root = response.RootElement;
        Assert.Equal(1, result);
        Assert.Equal("complete", root.GetProperty("stage").GetString());
        Assert.Equal(prefix, root.GetProperty("matchedPrefix").GetInt32());
        Assert.Equal(scanned, root.GetProperty("suffixChecked").GetInt32());
        Assert.Equal(found, root.GetProperty("suffixPresent").GetInt32());
        Assert.Equal(mode == "hole" ? 1 : 0, root.GetProperty("suffixSameMillisecond").GetInt32());
        Assert.Equal(mode == "hole" ? 1 : 0, root.GetProperty("suffixValuesMatched").GetInt32());
        Assert.Equal(mode == "wrong" ? 1 : 0, root.GetProperty("different").GetArrayLength());
        Assert.Equal(first, root.GetProperty("firstStoredInSuffix").Deserialize<long?>());
        Assert.True(endpoint.ReadOnly);
    }

    /// <summary>无效参数与嵌入式路径在发送请求之前失败。</summary>
    [Theory]
    [InlineData("0", 2)]
    [InlineData("1001", 2)]
    [InlineData("1", 1)]
    public async Task RejectsInvalidConfiguration(string count, int expected)
    {
        using var output = new StringWriter();
        using var endpoint = new MockEndpoint("ok");
        int result = await TelemetryAudit.RunAsync(["--audit-telemetry", "41", count], output,
            key => key == "IOTSHARP_AUDIT_ENDPOINT" ? "file:///tmp/example" : Settings(key), default, endpoint);
        Assert.Equal(expected, result);
        Assert.Equal(0, endpoint.Calls);
    }

    /// <summary>按受控分区读取位点和对应摄取键，错误分区不能进入设备查询和物理值核验。</summary>
    [Theory]
    [InlineData(true, 4, 0, 1)]
    [InlineData(false, 4, 0, 7)]
    [InlineData(false, 5, 1, 2)]
    public async Task PartitionAudit_UsesExactTopicAndChecksDevice(bool stats, int index, int expectedExit, int calls)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new StringWriter();
        var topic = Topic + $".p08.0{index}";
        using var endpoint = new MockEndpoint("ok", topic, Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"));
        int result = await TelemetryAudit.RunAsync(stats
                ? ["--audit-telemetry", "stats"] : ["--audit-telemetry", "41", "2"], output,
            key => key switch
            {
                "IOTSHARP_AUDIT_DATA_PARTITIONS" => "8",
                "IOTSHARP_AUDIT_PARTITION_INDEX" => index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => Settings(key)
            }, deadline.Token, endpoint);
        Assert.Equal(expectedExit, result);
        Assert.Equal(calls, endpoint.Calls);
        Assert.True(endpoint.ReadOnly);
        using var report = JsonDocument.Parse(output.ToString());
        Assert.Equal(topic, report.RootElement.GetProperty("topic").GetString());
        Assert.Equal(8, report.RootElement.GetProperty("dataPartitions").GetInt32());
        Assert.Equal(index, report.RootElement.GetProperty("partitionIndex").GetInt32());
        if (expectedExit != 0)
            Assert.Equal("browse", report.RootElement.GetProperty("stage").GetString());
    }

    /// <summary>缺少分区、错配原部署布局或旧版审批均在任何网络访问之前拒绝。</summary>
    [Theory]
    [InlineData("4", null, null, null)]
    [InlineData(null, null, "8", null)]
    [InlineData("3", "2", null, null)]
    [InlineData("2", "2", null, null)]
    [InlineData("2", "-1", null, null)]
    [InlineData("2", "1/other", null, null)]
    [InlineData("4", "2", "2", null)]
    [InlineData("1", "0", null, null)]
    [InlineData("2", "0", null, "IOTSHARP_NO_RULE_REVIEW")]
    [InlineData("2", "1", null, "SonnetMQ__TelemetryReconcileStartOffset")]
    [InlineData("8", "4", null, "SonnetMQ__TelemetryPreviewOffset")]
    public async Task PartitionAudit_RejectsAmbiguityBeforeReading(string? count, string? index, string? app, string? legacy)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new StringWriter();
        using var endpoint = new MockEndpoint("ok");
        int result = await TelemetryAudit.RunAsync(["--audit-telemetry", "stats"], output,
            key => key == legacy ? "41" : key switch
            {
                "SonnetMQ__DataPartitions" => app,
                "IOTSHARP_AUDIT_DATA_PARTITIONS" => count,
                "IOTSHARP_AUDIT_PARTITION_INDEX" => index,
                _ => Settings(key)
            }, deadline.Token, endpoint);
        Assert.Equal(2, result);
        Assert.Equal(0, endpoint.Calls);
        Assert.DoesNotContain("backlog", output.ToString());
    }

    private sealed class MockEndpoint(string mode, string topicName = Topic, Guid? device = null) : HttpMessageHandler
    {
        public readonly Guid Device = device ?? Guid.NewGuid();
        public int Calls;
        public bool ReadOnly = true;
        private int _points;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            var mq = $"/v1/db/queue/mq/{topicName}/";
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            ReadOnly &= request.Method == HttpMethod.Post && request.Headers.Authorization?.Parameter == Secret;
            if (mode == "redirect")
                return new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            if (path == mq + "stats")
            {
                int group = mode == "cursor" || (mode == "moved" && Calls > 1) ? 42 : 41;
                var consumerOffsets = new Dictionary<string, int>();
                if (mode != "no-group") consumerOffsets["group"] = group;
                return Response(JsonSerializer.Serialize(new { topic = topicName, nextOffset = 48, messageCount = mode == "trimmed" ? 6 : 7, consumerOffsets }));
            }
            if (path == mq + "browse")
            {
                ReadOnly &= body.RootElement.GetProperty("fromOffset").GetInt64() == 41 && body.RootElement.GetProperty("maxCount").GetInt32() == 2;
                var messages = new[] { 41, mode == "gap" ? 43 : 42 }.Select(offset => new
                {
                    topic = topicName, offset, timestampUtc = DateTimeOffset.UnixEpoch, headers = new { },
                    payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        ts = DateTime.UnixEpoch.AddSeconds(1), DeviceId = Device,
                        MsgBody = new { temperature = mode == "suffix" ? (object)"offline" : 23.5, mem_Total = (object?)null, empty = " " }
                    })
                });
                return Response(JsonSerializer.Serialize(new { messages }));
            }

            var sql = body.RootElement.GetProperty("sql").GetString()!;
            if (sql == $"DESCRIBE MEASUREMENT \"TelemetryData_{Device:N}\"")
            {
                ReadOnly &= path == "/v1/db/points/sql";
                return Response("""
                    {"type":"meta","columns":["column_name","column_type","data_type"]}
                    ["temperature","field","float64"]
                    ["temperature_string","field","string"]
                    ["__iotsharp_ingestion_key","field","string"]
                    {"type":"end","rowCount":3,"recordsAffected":-1}
                    """);
            }
            ReadOnly &= sql.StartsWith("SELECT ", StringComparison.Ordinal) && !sql.Contains(';');
            string End(int count) => JsonSerializer.Serialize(new { type = "end", rowCount = count, recordsAffected = -1 });
            if (path == "/v1/db/platform/sql")
            {
                ReadOnly &= sql.Contains(Device.ToString()) && sql.Contains("MountType") && sql.Contains("AS \"DeviceId\"");
                return Response("{\"type\":\"meta\",\"columns\":[\"DeviceId\"]}\n" +
                    (mode == "binding" ? $"[\"{Device}\"]\n" + End(1) : End(0)));
            }
            ReadOnly &= path == "/v1/db/points/sql";
            if (mode == "suffix")
            {
                ReadOnly &= sql.Contains("\"temperature_string\"") && !sql.Contains("\"temperature\"")
                    && !sql.Contains("mem_Total") && !sql.Contains("empty");
                var id = $"sonnetmq:telemetry:{topicName}:{(sql.Contains($"{topicName}:41'") ? 41 : 42)}";
                return Response("{\"type\":\"meta\",\"columns\":[\"time\",\"__iotsharp_ingestion_key\",\"temperature_string\"]}\n"
                    + $"[1000,\"{id}\",\"offline\"]\n" + End(1));
            }
            if (!sql.Contains("\"temperature\""))
            {
                string marker = $"sonnetmq:telemetry:{topicName}:42";
                bool exists = mode != "absent" && sql.Contains(marker);
                return Response("{\"type\":\"meta\",\"columns\":[\"time\",\"__iotsharp_ingestion_key\"]}\n"
                    + (exists ? $"[1000,\"{marker}\"]\n" + End(1) : End(0)));
            }
            _points++;
            string key = $"sonnetmq:telemetry:{topicName}:{(sql.Contains($"{topicName}:41'") ? 41 : 42)}";
            ReadOnly &= sql.Contains(key) && sql.Contains($"TelemetryData_{Device:N}");
            if (mode == "hole" && _points == 1 || mode == "absent" && _points == 2)
                return Response("{\"type\":\"meta\",\"columns\":[\"time\",\"__iotsharp_ingestion_key\",\"temperature\"]}\n" + End(0));
            string row = JsonSerializer.Serialize(new object[] { 1000, key, mode == "wrong" && _points >= 2 ? 24.5 : 23.5 });
            return Response("{\"type\":\"meta\",\"columns\":[\"time\",\"__iotsharp_ingestion_key\",\"temperature\"]}\n"
                + row + "\n" + (mode == "truncated" && _points == 2 ? "" : End(1)));
        }

        private static HttpResponseMessage Response(string data) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(data, Encoding.UTF8, "application/json")
        };
    }
}
