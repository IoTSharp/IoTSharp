using System.Buffers;
using System.Globalization;
using System.Text.Json;
using IoTSharp.Data;

namespace IoTSharp.Storage;

/// <summary>将同租户的队列消息编码为逐点回执请求。一条消息只占一个点，不能拆散字段。</summary>
internal static class SonnetDbReceiptEncoder
{
    private static ReadOnlySpan<byte> Prefix => "{\"precision\":\"ms\",\"points\":["u8;
    private static ReadOnlySpan<byte> Suffix => "]}"u8;

    /// <summary>
    /// 按设备内原顺序和实际 UTF-8 字节数分批。返回的 UUID 仅用于首次登记，重放时由持久化映射决定原批次。
    /// 编码过程不写库，字段异常下标相对于传入的设备消息列表，不能单凭下标确认前缀。
    /// </summary>
    internal static IReadOnlyList<SonnetDbPointReceiptBatch> Encode(string database, string measurement,
        Guid tenantId, IReadOnlyList<PlayloadData> messages, SonnetDBStorage? storage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(measurement);
        return EncodeCore(database, measurement, null, tenantId, messages, storage);
    }

    /// <summary>保留同一租户下的消息顺序，由设备映射指定每点目标。批次仅按点数和实际字节数拆分。</summary>
    internal static IReadOnlyList<SonnetDbPointReceiptBatch> EncodeMulti(string database,
        Func<Guid, string> measurement, Guid tenantId, IReadOnlyList<PlayloadData> messages, SonnetDBStorage? storage = null)
    {
        ArgumentNullException.ThrowIfNull(measurement);
        return EncodeCore(database, null, measurement, tenantId, messages, storage);
    }

    private static IReadOnlyList<SonnetDbPointReceiptBatch> EncodeCore(string database, string? measurement,
        Func<Guid, string>? resolve, Guid tenantId, IReadOnlyList<PlayloadData> messages, SonnetDBStorage? storage)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (tenantId == Guid.Empty || messages.Count == 0)
            throw new ArgumentException("逐点编码必须提供租户和至少一条消息。");

        int limit = resolve is null ? SonnetDbPointReceiptBatch.MaxPoints : SonnetDbPointReceiptBatch.MaxMultiMeasurementPoints;
        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<SonnetDbPointReceiptSource>(Math.Min(messages.Count, limit));
        var batches = new List<SonnetDbPointReceiptBatch>();
        var payload = new ArrayBufferWriter<byte>();
        var point = new ArrayBufferWriter<byte>();
        using var mapping = new SonnetDBStorage.ReceiptFieldMap(storage);
        using var writer = new Utf8JsonWriter(point);
        payload.Write(Prefix);
        for (int index = 0; index < messages.Count; index++)
        {
            SonnetDbWriteRecovery.DispatchToken.ThrowIfCancellationRequested();
            var message = messages[index];
            if (message is null || message.DeviceId == Guid.Empty || (resolve is null && message.DeviceId != messages[0].DeviceId)
                || string.IsNullOrWhiteSpace(message.IngestionKey) || !sourceIds.Add(message.IngestionKey))
                throw new ArgumentException("设备、写入目标或摄取身份无效。", nameof(messages));

            point.Clear();
            writer.Reset(point);
            WritePoint(writer, message, index, resolve?.Invoke(message.DeviceId), mapping);
            writer.Flush();
            if (point.WrittenCount > SonnetDbPointReceiptBatch.MaxPayloadBytes - Prefix.Length - Suffix.Length)
                throw new TelemetryFieldConflictException(index, message.DeviceId, "fields", "point_too_large");

            if (sources.Count == limit || (sources.Count != 0
                && payload.WrittenCount + 1 + point.WrittenCount + Suffix.Length > SonnetDbPointReceiptBatch.MaxPayloadBytes))
            {
                FinishBatch();
                payload.Clear();
                payload.Write(Prefix);
            }
            if (sources.Count != 0)
                payload.Write(","u8);
            payload.Write(point.WrittenSpan);
            sources.Add(new SonnetDbPointReceiptSource(tenantId, message.DeviceId, message.IngestionKey, 0));
        }
        FinishBatch();
        return batches;

        void FinishBatch()
        {
            payload.Write(Suffix);
            batches.Add(SonnetDbPointReceiptBatch.Prepare(database, measurement, Guid.NewGuid(), sources, payload.WrittenMemory));
            sources.Clear();
        }
    }

    /// <summary>省略未上报值，在生成原批次摘要前确定物理列名。非空值必须全部可编码。</summary>
    private static void WritePoint(Utf8JsonWriter writer, PlayloadData message, int index, string? measurement,
        SonnetDBStorage.ReceiptFieldMap mapping)
    {
        var timestamp = SonnetDBStorage.ToUnixMilliseconds(message.ts);
        if (timestamp < 0)
            throw Conflict("time", "invalid_timestamp");
        if (message.MsgBody is null)
            throw Conflict("fields", "empty_point");
        var names = measurement != null && message.MsgBody.Count > 1 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var (name, value) in message.MsgBody)
        {
            if (names != null && !names.Add(name))
                throw Conflict(name, "ambiguous_field");
            if (SonnetDBStorage.IsReservedColumnName(name)
                || string.Equals(name, SonnetDBStorage.IngestionKeyField, StringComparison.OrdinalIgnoreCase))
                throw Conflict(name, "reserved_field");
            if (string.IsNullOrWhiteSpace(name) || name.AsSpan().IndexOfAny(",=\n\r\t\"") >= 0)
                throw Conflict(name, "invalid_field_name");
            if (value is JsonElement { ValueKind: JsonValueKind.Undefined })
                throw Conflict(name, "missing_value");
            // 现有 JSON 数字按 Double 映射，不可把超出其精度的整数悄悄写成另一个值。
            if (value is JsonElement { ValueKind: JsonValueKind.Number } number)
            {
                if (number.TryGetInt64(out var integer))
                {
                    if ((Int128)(double)integer != integer)
                        throw Conflict(name, "integer_precision_loss");
                }
                else if (measurement != null && number.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') < 0)
                    throw Conflict(name, "integer_out_of_range");
            }
        }

        List<TelemetryData> fields;
        int supplied;
        try
        {
            fields = SonnetDBStorage.ToTelemetryData(message, out supplied);
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException or JsonException)
        {
            throw Conflict("fields", "unsupported_value");
        }
        if (fields.Count != supplied || (supplied == 0 && !SonnetDBStorage.HasOnlyEmptyMetrics(message)))
            throw Conflict("fields", "unsupported_value");
        // 全空消息仍占原有顺序中的一个点，只有系统摄取键，不产生业务字段。
        if (fields.Count != 0)
            mapping.Apply(message, fields, index);
        fields.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.KeyName, right.KeyName));
        writer.WriteStartObject();
        if (measurement is not null)
            writer.WriteString("measurement", measurement);
        writer.WriteNumber("t", timestamp);
        writer.WriteStartObject("tags");
        writer.WriteEndObject();
        writer.WriteStartObject("fields");
        foreach (var field in fields)
        {
            SonnetDbWriteRecovery.DispatchToken.ThrowIfCancellationRequested();
            if (!SonnetDBStorage.TryGetFieldValue(field, SonnetDBStorage.ToFieldDataType(field.Type), out var value))
                throw Conflict(field.KeyName, "unsupported_value");
            writer.WritePropertyName(field.KeyName);
            switch (value)
            {
                case long integer: writer.WriteNumberValue(integer); break;
                case bool flag: writer.WriteBooleanValue(flag); break;
                case string text: writer.WriteStringValue(text); break;
                case double number when double.IsFinite(number): WriteDouble(writer, number); break;
                default: throw Conflict(field.KeyName, "unsupported_value");
            }
            if (writer.BytesCommitted + writer.BytesPending > SonnetDbPointReceiptBatch.MaxPayloadBytes)
                throw Conflict(field.KeyName, "point_too_large");
        }
        writer.WriteString(SonnetDBStorage.IngestionKeyField, message.IngestionKey);
        writer.WriteEndObject();
        writer.WriteEndObject();
        SonnetMqProcessingMetrics.RecordTelemetryFields(fields.Count);

        TelemetryFieldConflictException Conflict(string name, string reason) => new(index, message.DeviceId, name, reason);
    }

    /// <summary>SonnetDB 用 JSON 数字的词法区分 INT 和 FLOAT，整数形式的浮点值也需保留小数点。</summary>
    private static void WriteDouble(Utf8JsonWriter writer, double number)
    {
        Span<byte> bytes = stackalloc byte[32];
        if (!number.TryFormat(bytes, out int length, "R", CultureInfo.InvariantCulture))
            throw new InvalidOperationException("浮点值无法按往返格式编码。");
        if (bytes[..length].IndexOfAny((byte)'.', (byte)'E', (byte)'e') < 0)
        {
            ".0"u8.CopyTo(bytes[length..]);
            length += 2;
        }
        writer.WriteRawValue(bytes[..length], skipInputValidation: true);
    }
}
