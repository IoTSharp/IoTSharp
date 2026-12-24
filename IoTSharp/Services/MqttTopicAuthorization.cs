using IoTSharp.Contracts;
using IoTSharp.Data;
using System;
using System.Linq;

namespace IoTSharp.Services;

/// <summary>按消息方向列举协议入口。任何新增路由都要先明确授权，不能回退为通用 Broker。</summary>
internal static class MqttTopicAuthorization
{
    internal enum Operation { Deny, Upload, AttributeRequest, RuleRpc, RpcReply, Gateway }

    /// <summary>网关的子设备使用业务名称，直连设备的名称不能充当别的设备的 GUID。</summary>
    internal static bool IsSelf(Device device, string target) =>
        target == "me" || target == device.Id.ToString("D")
        || (device.DeviceType == DeviceType.Device && target == device.Name && !Guid.TryParse(target, out _));

    internal static bool IsSegment(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(['/', '+', '#', '\0']) < 0;

    /// <summary>限制客户端发布的精确路由。五段上行 RPC 只供规则处理，六段下行请求专属平台。</summary>
    internal static Operation Classify(Device device, string topic, string responseTopic)
    {
        if (string.IsNullOrEmpty(topic) || topic.IndexOfAny(['+', '#', '\0']) >= 0)
            return Operation.Deny;
        var parts = topic.Split('/', 8);
        if (parts.Any(string.IsNullOrWhiteSpace))
            return Operation.Deny;
        if (parts is not ["devices", var target, _, ..])
        {
            if (device.DeviceType != DeviceType.Gateway || responseTopic != null)
                return Operation.Deny;
            var offset = parts switch
            {
                ["gateway" or "Gateway", ..] => 1,
                ["v1", "gateway", ..] => 2,
                _ => 0
            };
            return offset > 0 && parts.AsSpan(offset) is
                (["attributes" or "telemetry" or "connect" or "disconnect" or "xml" or "json" or "kepserverex"]
                or [_, "connect" or "disconnect"]) ? Operation.Gateway : Operation.Deny;
        }

        if (!IsSelf(device, target) && device.DeviceType != DeviceType.Gateway)
            return Operation.Deny;
        var action = parts.AsSpan(2) switch
        {
            ["telemetry" or "Telemetry" or "attributes" or "Attributes" or "alarm" or "Alarm"] => Operation.Upload,
            ["telemetry" or "Telemetry" or "attributes" or "Attributes", "xml" or "binary", _] => Operation.Upload,
            ["data" or "Data", "json" or "binary"] => Operation.Upload,
            ["attributes" or "Attributes", "request", _] => Operation.AttributeRequest,
            ["attributes" or "Attributes", "request", _, _, "xml" or "binary"] => Operation.AttributeRequest,
            ["rpc" or "Rpc", "request", _] => Operation.RuleRpc,
            ["rpc" or "Rpc", "response", _, _] => Operation.RpcReply,
            _ => Operation.Deny
        };
        if (responseTopic != null && (action != Operation.AttributeRequest ||
            responseTopic != AttributeResponse(target, parts.Length == 5 ? parts[4] : parts[5])))
            return Operation.Deny;
        return action;
    }

    /// <summary>保留 SDK 的方法、请求号单层占位符。设备段及任意层级的多级通配符一概拒绝。</summary>
    internal static bool CanSubscribe(Device device, string filter)
    {
        if (string.IsNullOrEmpty(filter) || filter.Contains('#'))
            return false;
        var parts = filter.Split('/', 7);
        if (parts is not ["devices", var target, _, ..] || !IsSegment(target))
            return false;
        if (!IsSelf(device, target) && device.DeviceType != DeviceType.Gateway)
            return false;
        return parts.AsSpan(2) switch
        {
            ["rpc" or "Rpc", "request", var method, var id] => (method == "+" || IsSegment(method)) && (id == "+" || IsSegment(id)),
            ["attributes", "response", var id] => id == "+" || IsSegment(id),
            ["attributes", "update"] or ["attributes", "update", ""] => true,
            _ => false
        };
    }

    internal static string AttributeResponse(string target, string id) => $"devices/{target}/attributes/response/{id}";

    /// <summary>内部投递按租户、客户和接入设备分区。属性响应还要绑定发起请求的连接。</summary>
    internal static string Prefix(Device device) =>
        $"$iotsharp/{device.TenantId:N}/{device.CustomerId:N}/{device.Id:N}/";

    internal static string ScopeTopic(Device device, Guid connection, string topic) =>
        Prefix(device) + (topic.Split('/', 5) is ["devices", _, "attributes", "response", _]
            ? $"{connection:N}/" : "device/") + topic;
}
