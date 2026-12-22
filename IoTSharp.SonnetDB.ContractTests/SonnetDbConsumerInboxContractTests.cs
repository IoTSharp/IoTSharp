using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB;
using SonnetDB.Configuration;
using SonnetDB.Data.Mq;
using SonnetDB.Hosting;
using SonnetDB.Query;
using Xunit;

namespace IoTSharp.SonnetDB.ContractTests;

/// <summary>在隔离的真实 SonnetDB 和 SonnetMQ 上校验收件箱、落盘回执、业务动作与消费组恢复。</summary>
public sealed partial class SonnetDbConsumerInboxContractTests
{
    private const string Database = "telemetry";
    private const string Topic = "iotsharp.services.datastream.telemetrydata";
    private const string Group = "iotsharp";
    private const string MqPath = $"/v1/db/{Database}/mq/{Topic}";
    private const string InboxPath = MqPath + "/inbox";

    /// <summary>首次 POST 与 GET 均丢失响应，重启后只能查询原批。ACK 丢失时按实际组位点收敛，未决动作禁止重放。</summary>
    [Fact]
    public async Task Restart_RecoversOriginalReceiptAndAck_AndFencesUnresolvedRule()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("iotsharp-inbox-contract-");
        var admin = Guid.NewGuid().ToString("N");
        var writer = Guid.NewGuid().ToString("N");
        var tenant = Guid.NewGuid();
        var device = Guid.NewGuid();
        SonnetDbPointReceiptSource Source(long offset) =>
            new(tenant, device, $"sonnetmq:telemetry:{Topic}:{offset}", 0);
        var first = Source(0);
        var second = Source(1);
        var third = Source(2);
        var original = Batch(0, first, second);
        var calls = 0;
        Task ApplyAsync()
        {
            calls++;
            return Task.CompletedTask;
        }

        try
        {
            var endpoint = await HostAsync(root, admin, writer, null, async (address, _, connection) =>
            {
                using var mq = new SndbMqClient(connection);
                await EnableAsync(address, admin, mq, token);
                Assert.Equal(0, await mq.PublishAsync(Topic, "a"u8.ToArray(), cancellationToken: token));
                Assert.Equal(1, await mq.PublishAsync(Topic, "b"u8.ToArray(), cancellationToken: token));
                Assert.Equal(new long[] { 0, 1 }, (await mq.PullAsync(Topic, Group, 2, token)).Select(m => m.Offset));
                using var inbox = new SonnetDbConsumerInbox(connection, Database);
                await inbox.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                var lost = new ReceiptTransport(original.Path, drop: 2);
                using var http = Client(address, writer, lost);
                var pending = await inbox.WriteAsync(http, Database, null, original, false, token);
                Assert.Equal(SonnetDbPointReceiptAction.Query, pending.Action);
                Assert.Equal(original.Sources, pending.Items.Select(item => item.Source));
                Assert.All(pending.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Unknown, item.Status));
                Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, lost.Methods);
                await AssertBlockedAsync(() => inbox.VerifyAcknowledgementAsync(Topic, 0, token));
                Assert.Equal(0, await NextAsync(mq, token));
            }, token);

            // 重开同一服务目录和端口。应用不继承连接、缓存、批次 UUID 或首次登记的组位点。
            await HostAsync(root, admin, writer, endpoint, async (address, services, connection) =>
            {
                using var mq = new SndbMqClient(connection);
                Assert.Equal(0, await NextAsync(mq, token));
                var recovery = new ReceiptTransport(original.Path, drop: 0);
                using var http = Client(address, writer, recovery);
                using (var resumed = new SonnetDbConsumerInbox(connection, Database))
                {
                    await resumed.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                    var result = await resumed.WriteAsync(http, Database, null, Batch(0, first, second), false, token);
                    Assert.Equal(SonnetDbPointReceiptAction.Complete, result.Action);
                    Assert.Equal(original.Sources, result.Items.Select(item => item.Source));
                    Assert.All(result.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, item.Status));
                    Assert.Equal(new[] { HttpMethod.Get }, recovery.Methods);
                    await resumed.ExecuteOnceAsync(tenant, device, first.MessageId, original.PayloadSha256, ApplyAsync, token);
                    await AssertBlockedAsync(() => resumed.VerifyAcknowledgementAsync(Topic, 1, token));
                    await resumed.RecordNoRulesAsync([(tenant, device, second.MessageId, original.PayloadSha256)], token);
                }

                using (var redelivered = new SonnetDbConsumerInbox(connection, Database))
                {
                    await redelivered.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                    await redelivered.ExecuteOnceAsync(tenant, device, first.MessageId, original.PayloadSha256, ApplyAsync, token);
                    Assert.Equal(1, calls);
                    await redelivered.VerifyAcknowledgementAsync(Topic, 1, token);
                    // 模拟消费方在原生 ACK 提交后断链。客户端没有响应，不能再调用一次确认。
                    using var ack = Client(address, writer, new ReceiptTransport(InboxPath, drop: 1));
                    using var body = Json("""{"consumerGroup":"iotsharp","action":"ack","offset":1}""");
                    await Assert.ThrowsAsync<HttpRequestException>(() => ack.PostAsync(InboxPath, body, token));
                }

                Assert.Equal(2, await NextAsync(mq, token));
                using var audit = Client(address, writer);
                await AssertProofAsync(audit, 2, token);
                Assert.Equal(2, await mq.PublishAsync(Topic, "c"u8.ToArray(), cancellationToken: token));
                Assert.Equal(2, Assert.Single(await mq.PullAsync(Topic, Group, 3, token)).Offset);
                var tail = Batch(2, third);
                using (var afterAck = new SonnetDbConsumerInbox(connection, Database))
                {
                    await afterAck.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                    using var writerHttp = Client(address, writer);
                    var result = await afterAck.WriteAsync(writerHttp, Database, null, tail, false, token);
                    Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, Assert.Single(result.Items).Status);
                    await Assert.ThrowsAsync<IOException>(() => afterAck.ExecuteOnceAsync(
                        tenant, device, third.MessageId, tail.PayloadSha256, () =>
                        {
                            calls++;
                            throw new IOException("已发出动作，执行端未返回结果。");
                        }, token));
                }

                using var blocked = new SonnetDbConsumerInbox(connection, Database);
                await blocked.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                await AssertBlockedAsync(() => blocked.ExecuteOnceAsync(
                    tenant, device, third.MessageId, tail.PayloadSha256, ApplyAsync, token));
                await AssertBlockedAsync(() => blocked.RecordNoRulesAsync(
                    [(tenant, device, third.MessageId, tail.PayloadSha256)], token));
                await AssertBlockedAsync(() => blocked.VerifyAcknowledgementAsync(Topic, 2, token));
                await AssertRejectedAsync(audit, InboxPath, """{"consumerGroup":"iotsharp","action":"ack","offset":2}""",
                    HttpStatusCode.Conflict, token);
                Assert.Equal(2, calls);
                Assert.Equal(2, await NextAsync(mq, token));

                Assert.True(services.GetRequiredService<TsdbRegistry>().TryGet(Database, out var db));
                var series = Assert.Single(db!.Catalog.Find("meter", new Dictionary<string, string> { ["host"] = "a" }));
                var keys = db.Query.Execute(new PointQuery(series.Id, "__iotsharp_ingestion_key", TimeRange.All, 4));
                Assert.Equal(new[] { first.MessageId, second.MessageId, third.MessageId }, keys.Select(p => p.Value.AsString()));
                var values = db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All, 4));
                Assert.Equal(new[] { 1.5, 2.5, 3.5 }, values.Select(p => p.Value.AsDouble()));
            }, token);
        }
        finally
        {
            Cleanup(root);
        }
    }

    /// <summary>独立实例先拒绝普通 ACK 和缺证明的原生 ACK，再验证单点和 640 点的完整确认路径。</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(640, false)]
    [InlineData(1, true)]
    [InlineData(640, true)]
    public async Task NativeAck_RequiresStoredResultsAndDecisions_AndCommitsWholePrefix(int count, bool combined)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("iotsharp-inbox-contract-");
        var admin = Guid.NewGuid().ToString("N");
        var writer = Guid.NewGuid().ToString("N");
        try
        {
            await HostAsync(root, admin, writer, null, async (address, services, connection) =>
            {
                using var mq = new SndbMqClient(connection);
                using var http = Client(address, writer);
                await EnableAsync(address, admin, mq, token);
                var tenant = Guid.NewGuid();
                var device = Guid.NewGuid();
                var sources = Enumerable.Range(0, count).Select(i =>
                    new SonnetDbPointReceiptSource(tenant, device, $"sonnetmq:telemetry:{Topic}:{i}", 0)).ToArray();
                var messages = sources.Select(s => new SndbMqPublishEntry(Encoding.UTF8.GetBytes(s.MessageId))).ToArray();
                var offsets = await mq.PublishManyAsync(Topic, messages, token);
                Assert.Equal(Enumerable.Range(0, count).Select(i => (long)i), offsets);
                var delivery = await mq.PullAsync(Topic, Group, count, token);
                Assert.Equal(offsets, delivery.Select(m => m.Offset));

                const string plain = """{"consumerGroup":"iotsharp","offset":0}""";
                const string unproven = """{"consumerGroup":"iotsharp","action":"ack","offset":0}""";
                await AssertRejectedAsync(http, MqPath + "/ack", plain, HttpStatusCode.BadRequest, token);
                Assert.Equal(0, await NextAsync(mq, token));
                await AssertRejectedAsync(http, InboxPath, unproven, HttpStatusCode.Conflict, token);
                Assert.Equal(0, await NextAsync(mq, token));

                using var inbox = new SonnetDbConsumerInbox(connection, Database, combined);
                await inbox.ReconcileConsumerAsync(Topic, Group, await NextAsync(mq, token), token);
                Assert.Equal(combined, inbox.UsesNativeIngest);
                var result = await inbox.WriteAsync(http, Database, null, Batch(0, sources), false, token);
                Assert.Equal(SonnetDbPointReceiptAction.Complete, result.Action);
                Assert.Equal(sources, result.Items.Select(item => item.Source));
                Assert.All(result.Items, item => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, item.Status));
                await AssertRejectedAsync(http, InboxPath, unproven, HttpStatusCode.Conflict, token);
                Assert.Equal(0, await NextAsync(mq, token));

                var skips = delivery.Select((m, i) =>
                    (tenant, device, sources[i].MessageId, Convert.ToHexStringLower(SHA256.HashData(m.Payload)))).ToArray();
                if (combined)
                {
                    Assert.Null(inbox.PrepareCompletion(Topic, 0, count, skips));
                    Assert.Null(inbox.PrepareCompletion(Topic + ".other", 0, count - 1, skips));
                    if (count > 1)
                        Assert.Null(inbox.PrepareCompletion(Topic, 0, count - 1, skips.Reverse().ToArray()));
                    var completion = inbox.PrepareCompletion(Topic, 0, count - 1, skips);
                    Assert.NotNull(completion);
                    Assert.Equal(0, await NextAsync(mq, token));
                    await completion(token);
                }
                else
                {
                    await inbox.RecordNoRulesAsync(skips, token);
                    await inbox.VerifyAcknowledgementAsync(Topic, count - 1, token);
                    Assert.Equal(0, await NextAsync(mq, token));
                    await inbox.AcknowledgeThroughAsync(Topic, count - 1, token);
                }
                Assert.Equal(count, await NextAsync(mq, token));
                await AssertProofAsync(http, count, token);
                Assert.Empty(await mq.PullAsync(Topic, Group, 1, token));

                Assert.True(services.GetRequiredService<TsdbRegistry>().TryGet(Database, out var db));
                var series = Assert.Single(db!.Catalog.Find("meter", new Dictionary<string, string> { ["host"] = "a" }));
                var keys = db.Query.Execute(new PointQuery(series.Id, "__iotsharp_ingestion_key", TimeRange.All, count + 1));
                Assert.Equal(sources.Select(s => s.MessageId), keys.Select(p => p.Value.AsString()));
                var values = db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All, count + 1));
                Assert.Equal(Enumerable.Range(0, count).Select(i => 1.5 + i), values.Select(p => p.Value.AsDouble()));
            }, token, combined);
        }
        finally
        {
            Cleanup(root);
        }
    }

    /// <summary>测试管理员仅负责初始化和启用保护，注册消费组和之后的业务调用使用读写账号。</summary>
    private static async Task EnableAsync(Uri address, string admin, SndbMqClient mq, CancellationToken token)
    {
        using var setup = Client(address, admin);
        using var db = Json("""{"name":"telemetry"}""");
        using var created = await setup.PostAsync("/v1/db", db, token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var sql = Json("""
            {"sql":"CREATE MEASUREMENT meter (host TAG, value FIELD FLOAT, __iotsharp_ingestion_key FIELD STRING)"}
            """);
        using var measurement = await setup.PostAsync("/v1/db/telemetry/sql", sql, token);
        measurement.EnsureSuccessStatusCode();
        Assert.Equal(0, await mq.EnsureConsumerGroupAsync(Topic, Group, token));
        using var body = Json("""{"consumerGroup":"iotsharp","action":"enable","offset":0,"receiptDatabase":"telemetry"}""");
        using var enabled = await setup.PostAsync(InboxPath, body, token);
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
    }

    /// <summary>不依赖消费客户端的本地缓存，重新查询服务端水位、处理证明和待处理批次。</summary>
    private static async Task AssertProofAsync(HttpClient http, long expected, CancellationToken token)
    {
        using var body = Json("""{"consumerGroup":"iotsharp","action":"read"}""");
        using var response = await http.PostAsync(InboxPath, body, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var state = result.RootElement;
        Assert.Equal(expected, state.GetProperty("nextOffset").GetInt64());
        var proof = state.GetProperty("lastProof").GetString();
        Assert.NotNull(proof);
        Assert.Equal(32, Convert.FromHexString(proof).Length);
        Assert.Equal(0, state.GetProperty("batches").GetArrayLength());
    }

    private static async Task AssertRejectedAsync(HttpClient http, string path, string json,
        HttpStatusCode expected, CancellationToken token)
    {
        using var body = Json(json);
        using var response = await http.PostAsync(path, body, token);
        Assert.Equal(expected, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (path == InboxPath)
            Assert.Equal("mq_inbox_conflict", result.RootElement.GetProperty("error").GetString());
        else
            Assert.StartsWith("mq_reliable_consumer_required:", result.RootElement.GetProperty("message").GetString());
    }

    /// <summary>仅在停服后清理当前测试创建的非链接临时子目录。</summary>
    private static void Cleanup(DirectoryInfo root)
    {
        root.Refresh();
        if (root.Exists && root.LinkTarget is null
            && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && root.Name.StartsWith("iotsharp-inbox-contract-", StringComparison.Ordinal))
            root.Delete(recursive: true);
    }

    /// <summary>每次投递使用新的候选 UUID，同一来源保持完全相同的原始点。</summary>
    private static SonnetDbPointReceiptBatch Batch(long firstOffset, params SonnetDbPointReceiptSource[] sources)
    {
        var points = sources.Select((source, index) => new
        {
            measurement = "meter",
            t = 1000 + firstOffset + index,
            tags = new { host = "a" },
            fields = new { value = 1.5 + firstOffset + index, __iotsharp_ingestion_key = source.MessageId }
        });
        return SonnetDbPointReceiptBatch.Prepare(Database, null, Guid.NewGuid(), sources,
            JsonSerializer.SerializeToUtf8Bytes(new { precision = "ms", points }));
    }

    /// <summary>仅接受业务层明确拒绝，不把取消、连接失败或其他异常当作保护生效。</summary>
    private static async Task AssertBlockedAsync(Func<Task> operation)
    {
        var error = await Record.ExceptionAsync(operation);
        Assert.True(error is InvalidDataException or InvalidOperationException
            or HttpRequestException { StatusCode: HttpStatusCode.Conflict }, error?.ToString() ?? "操作未被拒绝。");
    }

    private static async Task<long> NextAsync(SndbMqClient mq, CancellationToken token) =>
        (await mq.GetStatsAsync(Topic, token)).ConsumerOffsets[Group];

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static HttpClient Client(Uri address, string bearer, HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new HttpClientHandler()) { BaseAddress = address };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return http;
    }

    /// <summary>复用真实主机的生命周期和目录，只允许在回环地址执行。</summary>
    private static async Task<Uri> HostAsync(DirectoryInfo root, string admin, string writer, Uri? previous,
        Func<Uri, IServiceProvider, string, Task> verify, CancellationToken token, bool enableIngest = false)
    {
        await using var app = global::SonnetDB.Program.BuildApp([
            "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
            $"--Kestrel:Endpoints:Http:Url=http://127.0.0.1:{previous?.Port ?? 0}",
            "--SonnetDBServer:DataRoot", Path.Combine(root.FullName, "data"),
            "--SonnetDBServer:AutoLoadExistingDatabases=true", "--SonnetDBServer:MqSyncOnPublish=true",
            $"--SonnetDBServer:EnableMqInboxIngest={enableIngest}",
            $"--SonnetDBServer:Tokens:{admin}={ServerRoles.Admin}",
            $"--SonnetDBServer:Tokens:{writer}={ServerRoles.ReadWrite}",
            "--Logging:LogLevel:Default=Warning"
        ]);
        await app.StartAsync(token);
        try
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var address = new Uri(Assert.Single(addresses!.Addresses));
            Assert.True(address.IsLoopback);
            await verify(address, app.Services,
                $"Data Source=sonnetdb+http://{address.Authority}/{Database};Token={writer};Timeout=10;Protocol=rest");
            return address;
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await app.StopAsync(shutdown.Token);
        }
    }

    /// <summary>仅在真实服务成功返回后模拟通信中断，核对重拉始终访问首次登记的路径。</summary>
    private sealed class ReceiptTransport(string path, int drop) : DelegatingHandler(new HttpClientHandler())
    {
        internal List<HttpMethod> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            Methods.Add(request.Method);
            var response = await base.SendAsync(request, token);
            if (Methods.Count > drop)
                return response;
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await response.Content.ReadAsByteArrayAsync(token);
                throw new HttpRequestException("消费方未收到成功响应。");
            }
        }
    }
}
