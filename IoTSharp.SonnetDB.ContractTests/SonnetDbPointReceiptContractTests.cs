using System.Net;
using System.Net.Http.Headers;
using System.Text;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB;
using SonnetDB.Configuration;
using SonnetDB.Hosting;
using SonnetDB.Query;
using Xunit;

namespace IoTSharp.SonnetDB.ContractTests;

/// <summary>在本机独立数据目录启动真实服务端，验证应用回执关联和重放后的物理点数。</summary>
public sealed class SonnetDbPointReceiptContractTests
{
    [Fact]
    public async Task MixedBatch_ReconcilesOriginalSourcesAndRejectsChangedBytes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("iotsharp-receipt-contract-");
        var admin = Guid.NewGuid().ToString("N");
        var writer = Guid.NewGuid().ToString("N");
        try
        {
            await using var app = global::SonnetDB.Program.BuildApp([
                "--contentRoot", root.FullName, "--hostBuilder:reloadConfigOnChange=false",
                "--Kestrel:Endpoints:Http:Url=http://127.0.0.1:0",
                "--SonnetDBServer:DataRoot", Path.Combine(root.FullName, "data"),
                $"--SonnetDBServer:Tokens:{admin}={ServerRoles.Admin}",
                $"--SonnetDBServer:Tokens:{writer}={ServerRoles.ReadWrite}"
            ]);
            await app.StartAsync(token);
            try
            {
                var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
                var address = new Uri(Assert.Single(addresses!.Addresses));
                Assert.True(address.IsLoopback);
                using var client = new HttpClient { BaseAddress = address };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", admin);
                await CreateMeasurementAsync(client, token);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", writer);

                var tenant = Guid.NewGuid();
                var device = Guid.NewGuid();
                SonnetDbPointReceiptSource[] sources = [
                    new(tenant, device, "mq:42", 7),
                    new(tenant, device, "mq:43", 12),
                    new(tenant, device, "mq:44", 16)
                ];
                var payload = """
                    {"precision":"ms","points":[
                      {"t":1001,"tags":{"host":"a"},"fields":{"value":1.5}},
                      {"t":1002,"tags":{"host":"a"},"fields":{"value":"bad"}},
                      {"t":1003,"tags":{"host":"a"},"fields":{"value":3.5}}
                    ]}
                    """u8.ToArray();
                var batch = SonnetDbPointReceiptBatch.Prepare("telemetry", "meter", Guid.NewGuid(), sources, payload);
                var missing = await RequestAsync(client, batch, false, HttpStatusCode.NotFound, token);
                Assert.Equal(SonnetDbPointReceiptAction.Query, missing.Action);
                var saved = await batch.SubmitOnceAsync(client, backfill: false, token);
                Assert.Equal(SonnetDbPointReceiptAction.Complete, saved.Action);
                Assert.Equal(sources, saved.Items.Select(item => item.Source));
                Assert.Equal(
                    new[] { SonnetDbPointReceiptStatus.Confirmed, SonnetDbPointReceiptStatus.Failed, SonnetDbPointReceiptStatus.Confirmed },
                    saved.Items.Select(item => item.Status));
                Assert.Contains(saved.Items[1].ErrorCode, new[] { "point_rejected", "invalid_point" });

                var queried = await batch.QueryAsync(client, token);
                var replayed = await batch.SubmitOnceAsync(client, backfill: true, token);
                Assert.Equal(saved.Items.ToArray(), queried.Items.ToArray());
                Assert.Equal(saved.Items.ToArray(), replayed.Items.ToArray());

                // 只改一个空白字节也必须拒绝复用同一批次标识，原始回执不能被覆盖。
                var changed = SonnetDbPointReceiptBatch.Prepare("telemetry", "meter", batch.BatchId,
                    sources, new byte[] { 32 }.Concat(payload).ToArray());
                var conflict = await RequestAsync(client, changed, true, HttpStatusCode.Conflict, token);
                Assert.Equal(SonnetDbPointReceiptAction.Conflict, conflict.Action);
                var original = await RequestAsync(client, batch, false, HttpStatusCode.OK, token);
                Assert.Equal(saved.Items.ToArray(), original.Items.ToArray());

                await VerifyLostResponsesAsync(address, writer, Path.Combine(root.FullName, "receipts.db"),
                    new SonnetDbPointReceiptSource(tenant, device, "mq:45", 0), token);

                Assert.True(app.Services.GetRequiredService<TsdbRegistry>().TryGet("telemetry", out var db));
                var series = Assert.Single(db!.Catalog.Find("meter", new Dictionary<string, string> { ["host"] = "a" }));
                var values = db.Query.Execute(new PointQuery(series.Id, "value", TimeRange.All))
                    .Take(4).Select(point => point.Value.AsDouble()).ToArray();
                Assert.Equal(new[] { 1.5, 3.5, 4.5 }, values);
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await app.StopAsync(shutdown.Token);
            }
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget is null
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && root.Name.StartsWith("iotsharp-receipt-contract-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }

    /// <summary>服务端已完成写入，客户端却没有拿到回执。重开凭证库后，即使重新分批也只能查询原批次。</summary>
    private static async Task VerifyLostResponsesAsync(Uri address, string writer, string path,
        SonnetDbPointReceiptSource source, CancellationToken token)
    {
        var payload = """
            {"precision":"ms","points":[{"t":1004,"tags":{"host":"a"},"fields":{"value":4.5}}]}
            """u8.ToArray();
        var batch = SonnetDbPointReceiptBatch.Prepare("telemetry", "meter", Guid.NewGuid(), [source], payload);
        var transport = new LostReceiptHandler(batch.Path);
        using var client = new HttpClient(transport) { BaseAddress = address };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", writer);
        var unknown = await new SonnetDbReceiptJournal(path)
            .WriteAsync(client, "telemetry", "meter", batch, backfill: false, token);
        Assert.Equal(SonnetDbPointReceiptAction.Query, unknown.Action);
        Assert.Equal(SonnetDbPointReceiptStatus.Unknown, Assert.Single(unknown.Items).Status);
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get }, transport.Methods);

        var ruleCalls = 0;
        async Task ResumeAsync()
        {
            var redelivery = SonnetDbPointReceiptBatch.Prepare("telemetry", "meter", Guid.NewGuid(), [source], payload);
            var recovered = await new SonnetDbReceiptJournal(path)
                .WriteAsync(client, "telemetry", "meter", redelivery, backfill: false, token);
            Assert.Equal(SonnetDbPointReceiptAction.Complete, recovered.Action);
            var item = Assert.Single(recovered.Items);
            Assert.Equal(source, item.Source);
            Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, item.Status);
            await new SonnetDbRuleLedger(path).ExecuteOnceAsync(source.TenantId, source.DeviceId, source.MessageId,
                redelivery.PayloadSha256, () =>
                {
                    ruleCalls++;
                    return Task.CompletedTask;
                }, token);
        }

        await ResumeAsync();
        Assert.Equal(1, ruleCalls);
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get }, transport.Methods);
        // 模拟规则已完成、队列尚未收到 ACK 时再次重开。两份本地凭证均应生效。
        await ResumeAsync();
        Assert.Equal(1, ruleCalls);
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Get, HttpMethod.Get }, transport.Methods);
    }

    /// <summary>请求真实到达 Kestrel 并返回成功后，丢弃首次提交与首次自动查询的响应。</summary>
    private sealed class LostReceiptHandler(string originalPath) : DelegatingHandler(new HttpClientHandler())
    {
        internal List<HttpMethod> Methods { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(originalPath, request.RequestUri!.AbsolutePath);
            Methods.Add(request.Method);
            var response = await base.SendAsync(request, token);
            if (Methods.Count > 2)
                return response;

            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await response.Content.ReadAsByteArrayAsync(token);
                throw new HttpRequestException("模拟写入及首次查询的成功响应均丢失。");
            }
        }
    }

    /// <summary>仅用测试管理员创建隔离的业务库与数值列。</summary>
    private static async Task CreateMeasurementAsync(HttpClient client, CancellationToken token)
    {
        using var db = new StringContent("""{"name":"telemetry"}""", Encoding.UTF8, "application/json");
        using var created = await client.PostAsync("/v1/db", db, token);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var sql = new StringContent("""{"sql":"CREATE MEASUREMENT meter (host TAG, value FIELD FLOAT)"}""",
            Encoding.UTF8, "application/json");
        using var measurement = await client.PostAsync("/v1/db/telemetry/sql", sql, token);
        measurement.EnsureSuccessStatusCode();
    }

    /// <summary>写入和查询使用相同路径。提交时完整发送请求快照，返回前按原始来源解析响应。</summary>
    private static async Task<SonnetDbPointReceiptResult> RequestAsync(
        HttpClient client, SonnetDbPointReceiptBatch batch, bool post, HttpStatusCode expected, CancellationToken token)
    {
        using var content = post ? new ByteArrayContent(batch.Payload.ToArray()) : null;
        if (content is not null)
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = content is null
            ? await client.GetAsync(batch.Path, token)
            : await client.PostAsync(batch.Path, content, token);
        Assert.Equal(expected, response.StatusCode);
        return batch.Reconcile(response.StatusCode, await response.Content.ReadAsByteArrayAsync(token));
    }
}
