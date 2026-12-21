#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus;
using IoTSharp.Storage;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.Data;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed partial class SonnetDbComponentInitializationTests
{
    /// <summary>筛选只影响规则派发。空绑定的决定与实际执行共享凭证，重投遇到新绑定也不能补跑。</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("partial")]
    [InlineData("timeout")]
    [InlineData("malformed")]
    public async Task SonnetMQ_ReceiptRules_PreserveOrderAndDecisionOnRedelivery(string mode)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var recovery = SonnetDbWriteRecovery.Enable(timeout.Token);
        var receipts = new ReceiptHandler();
        using var client = new HttpClient(receipts) { BaseAddress = new Uri("http://receipts.test/") };
        var tenant = Guid.NewGuid();
        using var writer = new SonnetDbReceiptWriter(client, "telemetry", id => $"TelemetryData_{id:N}",
            Path.Combine(_root, "rule-decisions.db"),
            (ids, _) => Task.FromResult(ids.ToDictionary(id => id, _ => (Guid?)tenant)), 1, 1, multiMeasurement: true);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var messages = new[] { ReceiptMessage(a, "1", 1), ReceiptMessage(b, "2", 2), ReceiptMessage(a, "3", 3) };
        var calls = new List<(Guid Device, EventType Kind)>();
        var values = new List<int>();
        var checks = 0;
        var stores = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, source) =>
        {
            if (instrument.Meter.Name == "IoTSharp.SonnetMQ.Processing" && instrument.Name == "telemetry.store")
                source.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => Interlocked.Increment(ref stores));
        listener.Start();

        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, options =>
        {
            EventBusOption.RunRulesEventHander handler = (id, data, kind) =>
            {
                calls.Add((id, kind));
                if (kind == EventType.TelemetryArray)
                    values.Add(Convert.ToInt32(Assert.Single(Assert.IsType<List<TelemetryDataDto>>(data)).Value));
                return Task.CompletedTask;
            };
            if (mode == "empty")
                options.HasNoTelemetryRulesAsync = _ => Task.FromResult(++checks == 1);
            else
                options.ConfigureTelemetryRuleCheck(handler, _ => throw new InvalidOperationException(), batch =>
                {
                    var selected = ++checks > 1 ? batch : mode switch
                    {
                        "partial" => batch.Where(m => m.DeviceId == a).ToArray(),
                        "malformed" => batch.Take(1).ToArray(),
                        _ => throw new TimeoutException()
                    };
                    return Task.FromResult((selected, "binding"));
                });
            options.RunRules += handler;
        }, services => services.AddSingleton(writer));

        var subscriber = provider.GetRequiredService<ISubscriber>();
        await subscriber.StoreTelemetryDataBatch(messages);
        await subscriber.StoreTelemetryDataBatch(messages);
        var expected = mode switch
        {
            "empty" => Array.Empty<Guid>(),
            "partial" => new[] { a, a },
            _ => new[] { a, b, a }
        };
        Assert.Equal(2, checks);
        Assert.Equal(2, stores);
        Assert.Equal(3, Assert.Single(receipts.Posts).PointCount);
        Assert.Equal(expected.SelectMany(id => new[] { (id, EventType.Telemetry), (id, EventType.TelemetryArray) }), calls);
        Assert.Equal(mode switch { "empty" => Array.Empty<int>(), "partial" => new[] { 1, 3 }, _ => new[] { 1, 2, 3 } }, values);
    }

    /// <summary>回执已确认但规则预查被数据库拒绝时，保留原批，恢复后仍能取得一次规则执行权。</summary>
    [Theory]
    [InlineData("sql_overloaded", true)]
    [InlineData("sql_admission_timeout", false)]
    [InlineData(SonnetDbWriteRecovery.Required, true)]
    public async Task SonnetMQ_ReceiptRules_PrecheckRejected_StopsBeforeClaimingExecution(string code, bool select)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var recovery = SonnetDbWriteRecovery.Enable(timeout.Token);
        var receipts = new ReceiptHandler();
        using var client = new HttpClient(receipts) { BaseAddress = new Uri("http://receipts.test/") };
        using var writer = NewReceiptWriter(client, Path.Combine(_root, "precheck.db"), Guid.NewGuid());
        var messages = new[] { ReceiptMessage(Guid.NewGuid(), "1", 1) };
        var failure = new SndbServerException(code, "admission", HttpStatusCode.ServiceUnavailable);
        var calls = new List<EventType>();
        int checks = 0;
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, options =>
        {
            EventBusOption.RunRulesEventHander handler = (_, _, kind) =>
            {
                calls.Add(kind);
                return Task.CompletedTask;
            };
            if (select)
                options.ConfigureTelemetryRuleCheck(handler, _ => throw new InvalidOperationException(),
                    batch => ++checks == 1 ? throw failure : Task.FromResult((batch, "binding")));
            else
                options.HasNoTelemetryRulesAsync = _ => ++checks == 1 ? throw failure : Task.FromResult(false);
            options.RunRules += handler;
        }, services => services.AddSingleton(writer));

        var subscriber = provider.GetRequiredService<ISubscriber>();
        var rejection = await Assert.ThrowsAsync<SndbServerException>(() => subscriber.StoreTelemetryDataBatch(messages));
        Assert.True(SonnetDbWriteRecovery.IsTelemetryRulesRejected(rejection));
        Assert.Same(failure, rejection.InnerException);
        Assert.Empty(calls);
        Assert.Single(receipts.Posts);

        await subscriber.StoreTelemetryDataBatch(messages);
        await subscriber.StoreTelemetryDataBatch(messages);
        Assert.Equal(3, checks);
        Assert.Equal(new[] { EventType.Telemetry, EventType.TelemetryArray }, calls);
        Assert.Single(receipts.Posts);
        Assert.Empty(receipts.Gets);
    }

    /// <summary>明确拒绝只能完成其前缀，未确认时连规则预查也不能触及该消息。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonnetMQ_ReceiptRules_OnlyCheckConfirmedPrefix(bool unknown)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var recovery = SonnetDbWriteRecovery.Enable(timeout.Token);
        var handler = new ReceiptHandler { RejectValue = "reject", UnknownPost = unknown };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://receipts.test/") };
        using var writer = NewReceiptWriter(client, Path.Combine(_root, "prefix.db"), Guid.NewGuid());
        var a = Guid.NewGuid();
        var messages = new[] { ReceiptMessage(a, "1", 1), ReceiptMessage(a, "2", "reject"), ReceiptMessage(a, "3", 3) };
        var observed = new List<PlayloadData>();
        await using var provider = CreateConsumer(new RecordingTelemetryStorage(), 0, options =>
        {
            options.HasNoTelemetryRulesAsync = prefix =>
            {
                observed.AddRange(prefix);
                return Task.FromResult(true);
            };
            options.RunRules = (_, _, _) => throw new InvalidOperationException("无绑定时不能执行规则。");
        }, services => services.AddSingleton(writer));
        var subscriber = provider.GetRequiredService<ISubscriber>();
        if (unknown)
        {
            var error = await Record.ExceptionAsync(() => subscriber.StoreTelemetryDataBatch(messages));
            Assert.NotNull(error);
            Assert.IsType<SonnetDbReceiptPendingException>(error!.InnerException);
            Assert.Empty(observed);
        }
        else
        {
            var first = await Assert.ThrowsAsync<TelemetryFieldConflictException>(() => subscriber.StoreTelemetryDataBatch(messages));
            Assert.True(first.PrefixCompleted);
            Assert.Equal(1, first.MessageIndex);
            var head = await Assert.ThrowsAsync<TelemetryFieldConflictException>(() => subscriber.StoreTelemetryData(messages[1]));
            Assert.True(head.PrefixCompleted);
            Assert.Equal(0, head.MessageIndex);
            Assert.Same(messages[0], Assert.Single(observed));
        }
        Assert.Single(handler.Posts);
    }

    /// <summary>新空绑定判断不能覆盖未决动作或指纹冲突，且整批失败不残留部分完成凭证。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SonnetDB_ReceiptRules_NoBindingsRollbackOnUnresolvedOrMismatchedEntry(bool unresolved)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var tenant = Guid.NewGuid();
        var device = Guid.NewGuid();
        var path = Path.Combine(_root, "rule-rollback.db");
        var ledger = new SonnetDbRuleLedger(path);
        var calls = 0;
        Task Run() { calls++; return Task.CompletedTask; }
        if (unresolved)
            await Assert.ThrowsAsync<IOException>(() => ledger.ExecuteOnceAsync(tenant, device, "old", "fp",
                () => throw new IOException(), token));
        else
            await ledger.ExecuteOnceAsync(tenant, device, "old", "original", Run, token);
        Assert.Throws<InvalidOperationException>(() => ledger.RecordNoRules(
            [(tenant, device, "new", "fp"), (tenant, device, "old", "fp")], token));
        var reopened = new SonnetDbRuleLedger(path);
        await reopened.ExecuteOnceAsync(tenant, device, "new", "fp", Run, token);
        Assert.Equal(unresolved ? 1 : 2, calls);
        reopened.RecordNoRules([(tenant, device, "new", "fp"), (tenant, device, "next", "fp")], token);
        await reopened.ExecuteOnceAsync(tenant, device, "next", "fp", Run, token);
        Assert.Equal(unresolved ? 1 : 2, calls);
    }
}
