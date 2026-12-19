#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using IoTSharp.Data;
using IoTSharp.Storage;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class SonnetDbReceiptEncoderTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();

    private static PlayloadData Message(int offset, object value) => new()
    {
        DeviceId = Device,
        IngestionKey = $"mq:{offset}",
        ts = DateTime.UnixEpoch.AddMilliseconds(123),
        MsgBody = new Dictionary<string, object> { ["value"] = value }
    };

    private static IReadOnlyList<SonnetDbPointReceiptBatch> Encode(params PlayloadData[] messages)
        => SonnetDbReceiptEncoder.Encode("db", "sensor", Tenant, messages);

    [Fact]
    public void EncodesTypedValuesAndOriginalMessageIdentity()
    {
        var message = Message(42, 1.0);
        using var json = JsonDocument.Parse("""{"a": [1, "值"]}""");
        message.MsgBody["nested"] = json.RootElement;
        message.MsgBody["array"] = json.RootElement.GetProperty("a");
        message.MsgBody["readerStatus"] = "未连接";
        message.MsgBody["count"] = long.MaxValue;
        message.MsgBody["enabled"] = true;
        message.MsgBody["when"] = DateTime.SpecifyKind(DateTime.UnixEpoch.AddMilliseconds(50), DateTimeKind.Unspecified);
        message.MsgBody["binary"] = new byte[] { 1, 2, 3 };

        var batch = Assert.Single(Encode(message));
        Assert.Equal(new SonnetDbPointReceiptSource(Tenant, Device, "mq:42", 0), Assert.Single(batch.Sources));
        using var body = JsonDocument.Parse(batch.Payload);
        Assert.Equal("ms", body.RootElement.GetProperty("precision").GetString());
        var point = Assert.Single(body.RootElement.GetProperty("points").EnumerateArray());
        Assert.Equal(123L, point.GetProperty("t").GetInt64());
        Assert.Empty(point.GetProperty("tags").EnumerateObject());
        var fields = point.GetProperty("fields");
        Assert.Equal(9, fields.EnumerateObject().Count());
        Assert.Equal("mq:42", fields.GetProperty("__iotsharp_ingestion_key").GetString());
        Assert.Equal("1.0", fields.GetProperty("value").GetRawText());
        Assert.Equal(json.RootElement.GetRawText(), fields.GetProperty("nested").GetString());
        Assert.Equal(json.RootElement.GetProperty("a").GetRawText(), fields.GetProperty("array").GetString());
        Assert.Equal("未连接", fields.GetProperty("readerStatus").GetString());
        Assert.Equal(long.MaxValue, fields.GetProperty("count").GetInt64());
        Assert.True(fields.GetProperty("enabled").GetBoolean());
        Assert.Equal(50L, fields.GetProperty("when").GetInt64());
        Assert.Equal("AQID", fields.GetProperty("binary").GetString());
    }

    [Fact]
    public void SplitsAfter512PointsWithoutMergingEqualTimestampsOrChangingSourceOrder()
    {
        var messages = Enumerable.Range(0, 513).Select(i => Message(i, i)).ToArray();
        var batches = Encode(messages);
        Assert.Equal(new[] { 512, 1 }, batches.Select(b => b.Sources.Count));
        Assert.NotEqual(batches[0].BatchId, batches[1].BatchId);
        Assert.Equal(messages.Select(m => m.IngestionKey), batches.SelectMany(b => b.Sources).Select(s => s.MessageId));
        Assert.All(batches.SelectMany(b => b.Sources), s => Assert.Equal(0, s.OriginalIndex));
        using var tail = JsonDocument.Parse(batches[1].Payload);
        Assert.Equal(512, tail.RootElement.GetProperty("points")[0].GetProperty("fields").GetProperty("value").GetInt32());
    }

    [Fact]
    public void MultiMeasurement_SplitsAt640WithoutChangingDeviceOrderTimeOrKeys()
    {
        var other = Guid.NewGuid();
        var messages = Enumerable.Range(0, 641).Select(i =>
        {
            var message = Message(i, i);
            if (i % 2 != 0) message.DeviceId = other;
            return message;
        }).ToArray();
        var batches = SonnetDbReceiptEncoder.EncodeMulti("db", id => $"meter_{id:N}", Tenant, messages);
        Assert.Equal(new[] { 640, 1 }, batches.Select(b => b.Sources.Count));
        Assert.Equal(messages.Select(m => m.IngestionKey), batches.SelectMany(b => b.Sources).Select(s => s.MessageId));
        Assert.Equal($"/v1/db/db/points/receipts/{batches[0].BatchId:D}", batches[0].Path);
        using var body = JsonDocument.Parse(batches[0].Payload);
        var points = body.RootElement.GetProperty("points");
        Assert.Equal(640, points.GetArrayLength());
        Assert.All(points.EnumerateArray(), (point, i) =>
        {
            Assert.Equal("meter_" + messages[i].DeviceId.ToString("N"), point.GetProperty("measurement").GetString());
            Assert.Equal(123, point.GetProperty("t").GetInt64());
            Assert.Equal(messages[i].IngestionKey, point.GetProperty("fields").GetProperty("__iotsharp_ingestion_key").GetString());
        });
        var changed = batches[0].Sources.ToArray();
        changed[0] = changed[0] with { MessageId = "other" };
        Assert.Throws<ArgumentException>(() => SonnetDbPointReceiptBatch.Prepare("db", null,
            batches[0].BatchId, changed, batches[0].Payload));
    }

    [Fact]
    public void MultiMeasurement_RejectsAmbiguousColumnNames()
    {
        var message = Message(1, 1);
        message.MsgBody["VALUE"] = 2;
        var error = Assert.Throws<TelemetryFieldConflictException>(() =>
            SonnetDbReceiptEncoder.EncodeMulti("db", _ => "meter", Tenant, [message]));
        Assert.Equal("ambiguous_field", error.Reason);
    }

    [Theory]
    [InlineData("9223372036854775809")]
    [InlineData("-9223372036854775809")]
    public void MultiMeasurement_RejectsOutOfRangeIntegerBeforeDoubleConversion(string number)
    {
        using var json = JsonDocument.Parse(number);
        var error = Assert.Throws<TelemetryFieldConflictException>(() =>
            SonnetDbReceiptEncoder.EncodeMulti("db", _ => "meter", Tenant, [Message(1, json.RootElement)]));
        Assert.Equal("integer_out_of_range", error.Reason);
    }

    [Fact]
    public void MultiMeasurement_AccountsForEscapedTableNamesInByteBudget()
    {
        var messages = new[] { Message(1, "温度"), Message(2, "") };
        IReadOnlyList<SonnetDbPointReceiptBatch> EncodeBatch() =>
            SonnetDbReceiptEncoder.EncodeMulti("db", _ => "测量", Tenant, messages);
        int available = SonnetDbPointReceiptBatch.MaxPayloadBytes - Assert.Single(EncodeBatch()).Payload.Length;
        messages[1].MsgBody["value"] = new string('a', available);
        Assert.Equal(SonnetDbPointReceiptBatch.MaxPayloadBytes, Assert.Single(EncodeBatch()).Payload.Length);
        messages[1].MsgBody["value"] = new string('a', available + 1);
        Assert.Equal(new[] { 1, 1 }, EncodeBatch().Select(b => b.Sources.Count));
    }

    [Fact]
    public void ExactByteLimitIncludesEscapingCommaAndEnvelope()
    {
        var first = Message(1, "中\"");
        var second = Message(2, "");
        int remaining = SonnetDbPointReceiptBatch.MaxPayloadBytes - Assert.Single(Encode(first, second)).Payload.Length;
        second.MsgBody["value"] = new string('a', remaining);
        Assert.Equal(SonnetDbPointReceiptBatch.MaxPayloadBytes, Assert.Single(Encode(first, second)).Payload.Length);
        second.MsgBody["value"] = new string('a', remaining + 1);
        var split = Encode(first, second);
        Assert.Equal(2, split.Count);
        Assert.Equal(Assert.Single(Encode(first)).PayloadSha256, split[0].PayloadSha256);
        Assert.Equal(Assert.Single(Encode(second)).PayloadSha256, split[1].PayloadSha256);
    }

    [Fact]
    public void SingleOversizedPointCannotBeSplitAcrossRequests()
    {
        var message = Message(1, "");
        int available = SonnetDbPointReceiptBatch.MaxPayloadBytes - Assert.Single(Encode(message)).Payload.Length;
        message.MsgBody["value"] = new string('b', available);
        Assert.Equal(SonnetDbPointReceiptBatch.MaxPayloadBytes, Assert.Single(Encode(message)).Payload.Length);
        message.MsgBody["value"] = new string('b', available + 1);
        var error = Assert.Throws<TelemetryFieldConflictException>(() => Encode(Message(0, true), message));
        Assert.Equal(1, error.MessageIndex);
        Assert.Equal("point_too_large", error.Reason);
        Assert.False(error.PrefixCompleted);
    }

    [Theory]
    [InlineData("Time")]
    [InlineData("__iotsharp_ingestion_key")]
    [InlineData(" ")]
    [InlineData("key=value")]
    public void RejectsInvalidKeyEvenWhenOtherFieldsAreWritable(string key)
    {
        var invalid = Message(2, "ok");
        invalid.MsgBody[key] = 1;
        var error = Assert.Throws<TelemetryFieldConflictException>(() => Encode(Message(1, true), invalid));
        Assert.Equal(key, error.FieldName);
        Assert.Equal(1, error.MessageIndex);
        Assert.Equal(Device, error.DeviceId);
    }

    [Fact]
    public void RejectsEmptyOrLossyPointsWithoutSilentlyDroppingFields()
    {
        var empty = Message(1, true);
        empty.MsgBody.Clear();
        Assert.Throws<TelemetryFieldConflictException>(() => Encode(empty));
        var incomplete = Message(2, true);
        incomplete.MsgBody["missing"] = null!;
        Assert.Throws<TelemetryFieldConflictException>(() => Encode(incomplete));
        Assert.Throws<TelemetryFieldConflictException>(() => Encode(Message(3, double.NaN)));
        Assert.Throws<TelemetryFieldConflictException>(() => Encode(Message(4, double.PositiveInfinity)));
        using var largeInteger = JsonDocument.Parse("9007199254740993");
        Assert.Throws<TelemetryFieldConflictException>(() => Encode(Message(5, largeInteger.RootElement)));
    }

    [Fact]
    public void RejectsMissingOrAmbiguousIdentitiesAcrossBatchBoundaries()
    {
        Assert.Throws<ArgumentException>(() => Encode());
        var other = Message(1, 1);
        other.DeviceId = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => Encode(Message(0, 0), other));
        var messages = Enumerable.Range(0, 513).Select(i => Message(i, i)).ToArray();
        messages[^1].IngestionKey = messages[0].IngestionKey;
        Assert.Throws<ArgumentException>(() => Encode(messages));
    }

    [Fact]
    public void HonorsConsumerCancellation()
    {
        using var scope = SonnetDbWriteRecovery.Enable(new CancellationToken(canceled: true));
        Assert.Throws<OperationCanceledException>(() => Encode(Message(1, true)));
    }
}
