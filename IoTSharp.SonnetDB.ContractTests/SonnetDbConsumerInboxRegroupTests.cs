using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IoTSharp.Storage;
using SonnetDB.Data.Mq;
using Xunit;

namespace IoTSharp.SonnetDB.ContractTests;

/// <summary>使用独立 SonnetMQ 服务测试跨批、跨租户、未决和篡改保护。</summary>
public sealed partial class SonnetDbConsumerInboxContractTests
{
    private const string Db = "telemetry";
    private readonly Guid _device = Guid.NewGuid();
    private readonly Guid _tenant = Guid.NewGuid();

    private SonnetDbPointReceiptBatch Batch(Guid tenant, int value, params long[] offsets)
    {
        var sources = offsets.Select(offset => new SonnetDbPointReceiptSource(tenant, _device,
            $"sonnetmq:telemetry:{Topic}:{offset}", 0)).ToArray();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            precision = "ms", points = sources.Select(s => new
            {
                measurement = "meter", t = 123L, tags = new { host = "a" },
                fields = new { value = value + 0.5, __iotsharp_ingestion_key = s.MessageId }
            })
        });
        return SonnetDbPointReceiptBatch.Prepare(Db, null, Guid.NewGuid(), sources, payload);
    }

    /// <summary>同毫秒跨租户分组，第一轮只 ACK 首点，重启后将两批拼接，已完成尾点不得重写。</summary>
    [Fact]
    public async Task RegroupedReplay_RequiresExactSourcesAndMaintainsPrefix()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = Directory.CreateTempSubdirectory("iotsharp-inbox-contract-");
        var admin = Guid.NewGuid().ToString("N");
        var writer = Guid.NewGuid().ToString("N");
        var other = Guid.NewGuid();
        var handler = new Receipts();
        var original = Batch(_tenant, 7, 0, 2);
        var middle = Batch(other, 1, 1);
        try
        {
            await HostAsync(root, admin, writer, null, async (address, _, connection) =>
            {
                using var client = Client(address, writer, handler);
                using var mq = new SndbMqClient(connection);
                await EnableAsync(address, admin, mq, token);
                await mq.PublishManyAsync(Topic, Enumerable.Range(0, 4)
                    .Select(i => new SndbMqPublishEntry(BitConverter.GetBytes(i))).ToArray(), token);
                using (var first = new SonnetDbConsumerInbox(connection, Db))
                {
                    await first.ReconcileConsumerAsync(Topic, Group, 0, token);
                    await first.WriteAsync(client, Db, null, original, false, token);
                    await first.RecordNoRulesAsync([(_tenant, _device, original.Sources[0].MessageId, "first")], token);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => first.VerifyAcknowledgementAsync(Topic, 2, token));
                    await first.VerifyAcknowledgementAsync(Topic, 0, token);
                    await first.AcknowledgeThroughAsync(Topic, 0, token);
                }

                using var next = new SonnetDbConsumerInbox(connection, Db);
                await Assert.ThrowsAsync<InvalidDataException>(() => next.ReconcileConsumerAsync(Topic, Group, 0, token));
                await next.ReconcileConsumerAsync(Topic, Group, 1, token);
                await Assert.ThrowsAsync<InvalidDataException>(() => next.WriteAsync(client, Db, null, original, false, token));
                await Assert.ThrowsAsync<InvalidDataException>(() => next.WriteAsync(client, Db, null, Batch(other, 7, 2), false, token));
                await Assert.ThrowsAsync<InvalidDataException>(() => next.WriteAsync(client, Db, null, Batch(_tenant, 8, 2), false, token));
                await Assert.ThrowsAsync<InvalidDataException>(() => next.WriteAsync(client, Db, null, middle, false, token,
                    new HashSet<string> { middle.Sources[0].MessageId }));
                await next.WriteAsync(client, Db, null, middle, false, token);
                var regrouped = Batch(_tenant, 7, 2, 3);
                var result = await next.WriteAsync(client, Db, null, regrouped, false, token);
                Assert.All(result.Items, i => Assert.Equal(SonnetDbPointReceiptStatus.Confirmed, i.Status));
                Assert.Equal(new[] { 2, 1, 1 }, handler.PostSizes);
                await next.RecordNoRulesAsync([(other, _device, middle.Sources[0].MessageId, "middle"),
                    (_tenant, _device, regrouped.Sources[0].MessageId, "tail"),
                    (_tenant, _device, regrouped.Sources[1].MessageId, "new")], token);
                await next.VerifyAcknowledgementAsync(Topic, 3, token);
                await next.AcknowledgeThroughAsync(Topic, 3, token);
                await Assert.ThrowsAsync<InvalidDataException>(() => next.ReconcileConsumerAsync(Topic, "other", 4, token));
            }, token);
        }
        finally
        {
            Cleanup(root);
        }
    }

    private sealed class Receipts : DelegatingHandler
    {
        public Receipts() : base(new HttpClientHandler()) { }
        public List<int> PostSizes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var payload = await request.Content!.ReadAsByteArrayAsync(token);
            using var document = JsonDocument.Parse(payload);
            var count = document.RootElement.GetProperty("points").GetArrayLength();
            PostSizes.Add(count);
            return await base.SendAsync(request, token);
        }
    }
}
