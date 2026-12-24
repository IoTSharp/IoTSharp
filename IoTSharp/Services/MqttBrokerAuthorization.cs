using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.AspNetCore.Routing;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static IoTSharp.Services.MqttTopicAuthorization;

namespace IoTSharp.Services;

/// <summary>内置 Broker 的唯一发布入口。在控制器绑定、数据库变更和业务入队之前完成授权。</summary>
internal sealed class MqttBrokerAuthorization(MqttServer server, IServiceScopeFactory scopes,
    ILogger<MqttBrokerAuthorization> logger) : IPublishEventProvider
{
    public event Func<InterceptingPublishEventArgs, Task> OnPublishAsync;
    private sealed record PendingCall(Guid Target, TaskCompletionSource<byte[]> Result);
    private readonly ConcurrentDictionary<string, PendingCall> _calls = new(StringComparer.Ordinal);

    /// <summary>按连接中的身份查当前归属。需要访问子设备数据或控制子设备时，必须已唯一绑定到该网关。</summary>
    private async Task<Guid?> ResolveAsync(MqttDeviceSession session, string target, CancellationToken cancellation)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var device = session.Device;
        if (!await session.IsCurrentAsync(db, cancellation))
            return null;
        if (IsSelf(device, target))
            return device.Id;
        if (device.DeviceType != DeviceType.Gateway)
            return null;
        var children = await db.Device.AsNoTracking().WithActiveOwnership()
            .Where(d => d.Owner.Id == device.Id && d.TenantId == device.TenantId
                && d.CustomerId == device.CustomerId && d.DeviceType == DeviceType.Device && d.Name == target)
            .Select(d => new { d.Id, d.Name }).Take(2).ToListAsync(cancellation);
        return children.Count == 1 && children[0].Name == target ? children[0].Id : null;
    }

    /// <summary>对每个订阅单独授权。Broker 中不存在全局的 me 订阅或按名称共享的子设备订阅。</summary>
    internal async Task SubscribeAsync(InterceptingSubscriptionEventArgs args)
    {
        var filter = args.TopicFilter.Topic;
        if (args.SessionItems[nameof(MqttDeviceSession)] is MqttDeviceSession session
            && session.IdentityType != IdentityType.ProductToken && CanSubscribe(session.Device, filter)
            && await ResolveAsync(session, filter.Split('/')[1], args.CancellationToken) != null)
        {
            args.TopicFilter.Topic = ScopeTopic(session.Device, session.Connection, filter);
            return;
        }
        args.ProcessSubscription = false;
        args.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;
    }

    /// <summary>MQTTnet 在触发退订事件前查找订阅，所以在入站包阶段转换相同的内部前缀。</summary>
    internal Task ScopeUnsubscribeAsync(InterceptingPacketEventArgs args)
    {
        if (args.Packet is MqttUnsubscribePacket packet &&
            args.SessionItems[nameof(MqttDeviceSession)] is MqttDeviceSession session)
        {
            for (var index = 0; index < packet.TopicFilters.Count; index++)
                packet.TopicFilters[index] = ScopeTopic(session.Device, session.Connection, packet.TopicFilters[index]);
        }
        return Task.CompletedTask;
    }

    /// <summary>出站按实际接收会话复核凭据和网关绑定，只在发往客户端前还原协议主题。</summary>
    internal async Task DeliverAsync(InterceptingPacketEventArgs args)
    {
        if (args.Packet is not MqttPublishPacket packet)
            return;
        args.ProcessPacket = false;
        if (args.SessionItems[nameof(MqttDeviceSession)] is not MqttDeviceSession session ||
            session.IdentityType == IdentityType.ProductToken)
            return;
        var prefix = Prefix(session.Device);
        if (!packet.Topic.StartsWith(prefix, StringComparison.Ordinal))
            return;
        var separator = packet.Topic.IndexOf('/', prefix.Length);
        if (separator < 0)
            return;
        var topic = packet.Topic[(separator + 1)..];
        if (ScopeTopic(session.Device, session.Connection, topic) != packet.Topic ||
            !CanSubscribe(session.Device, topic))
            return;
        var parts = topic.Split('/');
        var target = await ResolveAsync(session, parts[1], args.CancellationToken);
        if (target == null)
            return;
        if (parts[2] == "rpc" && (!_calls.TryGetValue(ResponseKey(session.Device, parts[1], parts[4], parts[5]),
            out var call) || call.Target != target))
            return;
        packet.Topic = topic;
        args.ProcessPacket = true;
    }

    /// <summary>上行只交给授权的业务处理器，绝不把原始消息再广播给订阅者。内部注入按会话对象识别。</summary>
    internal async Task PublishAsync(InterceptingPublishEventArgs args)
    {
        var message = args.ApplicationMessage;
        if (ReferenceEquals(args.SessionItems, server.ServerSessionItems))
        {
            args.ProcessPublish = !message.Retain && message.Topic.StartsWith("$iotsharp/", StringComparison.Ordinal);
            return;
        }

        args.ProcessPublish = false;
        args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
        if (args.SessionItems[nameof(MqttDeviceSession)] is not MqttDeviceSession session || message.Retain)
            return;
        var action = Classify(session.Device, message.Topic, message.ResponseTopic);
        if (action == Operation.Deny)
            return;
        var parts = message.Topic.Split('/');
        // 共享产品密钥不能证明单台设备的控制身份，只允许上报本机的遥测和属性。
        if (session.IdentityType == IdentityType.ProductToken &&
            !(action == Operation.Gateway && session.Device.DeviceType == DeviceType.Gateway
              || action == Operation.Upload && IsSelf(session.Device, parts[1])
                 && parts[2] is "telemetry" or "Telemetry" or "attributes" or "Attributes"))
            return;

        try
        {
            var target = await ResolveAsync(session,
                action is Operation.Gateway or Operation.Upload ? "me" : parts[1], args.CancellationToken);
            if (target == null)
                return;
            if (action == Operation.RpcReply)
            {
                var key = ResponseKey(session.Device, parts[1], parts[4], parts[5]);
                if (_calls.TryGetValue(key, out var call) && call.Target == target
                    && call.Result.TrySetResult(message.Payload.ToArray()))
                    args.Response.ReasonCode = MqttPubAckReasonCode.Success;
                return;
            }
            if (OnPublishAsync == null)
                return;
            args.Response.ReasonCode = MqttPubAckReasonCode.Success;
            await OnPublishAsync(args);
            if (!args.ProcessPublish && args.Response.ReasonCode == MqttPubAckReasonCode.Success)
                args.Response.ReasonCode = MqttPubAckReasonCode.UnspecifiedError;
        }
        catch (Exception ex)
        {
            args.Response.ReasonCode = MqttPubAckReasonCode.UnspecifiedError;
            logger.LogWarning("MQTT operation failed. DeviceId={DeviceId}, ErrorType={ErrorType}",
                session.Device.Id, ex.GetType().Name);
        }
        finally
        {
            args.ProcessPublish = false;
        }
    }

    private static string ResponseKey(Device recipient, string name, string method, string requestId) =>
        Prefix(recipient) + $"devices/{name}/rpc/response/{method}/{requestId}";

    /// <summary>平台以已授权的目标发起下行调用。只有同一接入设备对该目标、方法和请求号的首次回复有效。</summary>
    internal async Task<byte[]> InvokeAsync(Device target, string method, string payload, TimeSpan timeout,
        CancellationToken cancellation)
    {
        var recipient = target.Owner ?? target;
        var name = target.Owner == null ? target.Id.ToString("D") : target.Name;
        if (!IsSegment(name) || !IsSegment(method) || (target.Owner != null && IsSelf(recipient, name)))
            throw new ArgumentException("Invalid RPC target or method.");
        var id = Guid.NewGuid().ToString("N");
        var key = ResponseKey(recipient, name, method, id);
        var call = new PendingCall(target.Id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_calls.TryAdd(key, call))
            throw new InvalidOperationException();
        try
        {
            var topic = ScopeTopic(recipient, Guid.Empty, $"devices/{name}/rpc/request/{method}/{id}");
            await server.PublishAsync(MqttExtension.ServerSenderClientId, topic, payload);
            return await call.Result.Task.WaitAsync(timeout, cancellation);
        }
        catch (TimeoutException ex)
        {
            throw new MqttCommunicationTimedOutException(ex);
        }
        finally
        {
            _calls.TryRemove(key, out _);
        }
    }
}
