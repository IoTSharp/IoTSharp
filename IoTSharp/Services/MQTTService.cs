using IoTSharp.EventBus;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet.Protocol;
using MQTTnet.Server;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace IoTSharp.Services
{
    public class MQTTService
    {
        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly MqttServer _serverEx;
        private readonly IPublisher _queue;
        private readonly ConcurrentDictionary<Guid, MqttConnectState> _connectStates = new();
        private readonly Channel<DeviceConnectStatus> _connectStatusQueue;
        private DateTime _connectStatusPublishPausedUntil = DateTime.MinValue;
        private const string CertificateSessionKey = "DeviceCertificateThumbprint";
        internal const string CertificateAuthenticationAction = "AuthenticateDeviceCertificate";
        private static readonly TimeSpan MqttDisconnectGracePeriod = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan MqttConnectStatusPublishFailureBackoff = TimeSpan.FromSeconds(30);
        private static readonly SemaphoreSlim MqttAuthDatabaseGate = new(4, 4);

        public MQTTService(ILogger<MQTTService> logger, IServiceScopeFactory scopeFactor, MqttServer serverEx, IPublisher queue)
        {
            _logger = logger;
            _scopeFactor = scopeFactor;
            _serverEx = serverEx;
            _queue = queue;
            _connectStatusQueue = Channel.CreateBounded<DeviceConnectStatus>(new BoundedChannelOptions(10000)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _ = Task.Run(ProcessConnectStatusQueueAsync);
        }

        /// <summary>断开使用已吊销或替换证书的当前 Broker 会话。</summary>
        public async Task DisconnectCertificateSessionsAsync(string thumbprint)
        {
            if (string.IsNullOrWhiteSpace(thumbprint))
            {
                return;
            }

            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var connected = await _serverEx.GetClientsAsync().WaitAsync(deadline.Token);
                foreach (var client in connected.Where(client => client.Session.Items.Contains(CertificateSessionKey) &&
                    string.Equals(client.Session.Items[CertificateSessionKey] as string, thumbprint,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    await client.DisconnectAsync().WaitAsync(deadline.Token);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to disconnect MQTT sessions for certificate {Thumbprint}", thumbprint);
            }
        }

        internal Task Server_ClientConnectedAsync(ClientConnectedEventArgs e)
        {
            if (e.SessionItems[nameof(Device)] is Device device)
                QueueConnectStatus(device.Id, ConnectStatus.Connected);
            return Task.CompletedTask;
        }

        private sealed class MqttConnectState
        {
            public ConnectStatus? PublishedStatus { get; set; }

            public bool DisconnectPending { get; set; }

            public long Version { get; set; }
        }

        private void QueueConnectStatus(Guid deviceId, ConnectStatus status)
        {
            if (_connectStatusPublishPausedUntil > DateTime.UtcNow)
            {
                return;
            }

            var state = _connectStates.GetOrAdd(deviceId, static _ => new MqttConnectState());
            DeviceConnectStatus immediateStatus = null;
            long disconnectVersion = 0;

            lock (state)
            {
                state.Version++;

                if (status == ConnectStatus.Connected)
                {
                    state.DisconnectPending = false;
                    if (state.PublishedStatus == ConnectStatus.Connected)
                    {
                        return;
                    }

                    state.PublishedStatus = ConnectStatus.Connected;
                    immediateStatus = new DeviceConnectStatus(deviceId, ConnectStatus.Connected);
                }
                else
                {
                    if (state.PublishedStatus != ConnectStatus.Connected)
                    {
                        state.DisconnectPending = false;
                        return;
                    }

                    state.DisconnectPending = true;
                    disconnectVersion = state.Version;
                }
            }

            if (immediateStatus != null)
            {
                TryWriteConnectStatus(immediateStatus);
                return;
            }

            _ = Task.Run(() => QueueDisconnectAfterGraceAsync(deviceId, disconnectVersion));
        }

        private async Task QueueDisconnectAfterGraceAsync(Guid deviceId, long version)
        {
            try
            {
                await Task.Delay(MqttDisconnectGracePeriod);

                if (_connectStatusPublishPausedUntil > DateTime.UtcNow)
                {
                    return;
                }

                if (!_connectStates.TryGetValue(deviceId, out var state))
                {
                    return;
                }

                DeviceConnectStatus status;
                lock (state)
                {
                    if (!state.DisconnectPending
                        || state.Version != version
                        || state.PublishedStatus != ConnectStatus.Connected)
                    {
                        return;
                    }

                    state.DisconnectPending = false;
                    state.PublishedStatus = ConnectStatus.Disconnected;
                    status = new DeviceConnectStatus(deviceId, ConnectStatus.Disconnected);
                }

                TryWriteConnectStatus(status);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT disconnect grace processing failed. DeviceId={DeviceId}", deviceId);
            }
        }

        private void TryWriteConnectStatus(DeviceConnectStatus status)
        {
            if (!_connectStatusQueue.Writer.TryWrite(status))
            {
                _logger.LogWarning("MQTT connect status queue is full. DeviceId={DeviceId}, Status={Status}", status.DeviceId, status.ConnectStatus);
            }
        }

        private async Task ProcessConnectStatusQueueAsync()
        {
            await foreach (var status in _connectStatusQueue.Reader.ReadAllAsync())
            {
                try
                {
                    await _queue.PublishConnect(status.DeviceId, status.ConnectStatus);
                }
                catch (Exception ex)
                {
                    _connectStatusPublishPausedUntil = DateTime.UtcNow.Add(MqttConnectStatusPublishFailureBackoff);
                    _logger.LogWarning(ex, "Failed to publish MQTT connect status. Publishing is paused briefly. DeviceId={DeviceId}, Status={Status}", status.DeviceId, status.ConnectStatus);
                    await Task.Delay(MqttConnectStatusPublishFailureBackoff);
                }
            }
        }

        internal Task Server_ClientDisconnected(ClientDisconnectedEventArgs args)
        {
            if (args.SessionItems[nameof(Device)] is Device device)
                QueueConnectStatus(device.Id, ConnectStatus.Disconnected);
            return Task.CompletedTask;
        }

        /// <summary>所有传输使用同一认证入口。客户端标识、回环地址和旧会话都不是身份凭据。</summary>
        internal async Task Server_ClientConnectionValidator(ValidatingConnectionEventArgs connection)
        {
            connection.ReasonCode = MqttConnectReasonCode.NotAuthorized;
            // MQTTnet 可在非清洁连接中复用旧会话的 Items、订阅和未发送队列。
            if (connection.CleanSession != true || connection.SessionExpiryInterval != 0 ||
                string.IsNullOrWhiteSpace(connection.ClientId) || connection.ClientId == MqttExtension.ServerSenderClientId)
                return;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await MqttAuthDatabaseGate.WaitAsync(deadline.Token);
                try
                {
                    using var scope = _scopeFactor.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var thumbprint = connection.ClientCertificate?.Thumbprint;
                    var device = await MqttDeviceSession.AuthenticateAsync(db, thumbprint,
                        connection.UserName, connection.Password, deadline.Token);
                    if (device == null)
                    {
                        connection.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                        return;
                    }

                    if (thumbprint != null)
                    {
                        db.AuditLog.Add(new AuditLog
                        {
                            TenantId = device.TenantId,
                            CustomerId = device.CustomerId,
                            UserId = "mqtt",
                            UserName = "MQTT Broker",
                            ObjectType = ObjectType.Device,
                            ObjectID = device.Id,
                            ObjectName = device.Name,
                            ActionName = CertificateAuthenticationAction,
                            ActionData = thumbprint,
                            ActionResult = "认证通过"
                        });
                        await db.SaveChangesAsync(deadline.Token);
                        connection.SessionItems[CertificateSessionKey] = thumbprint;
                    }

                    var session = new MqttDeviceSession(device);
                    connection.SessionItems[nameof(MqttDeviceSession)] = session;
                    connection.SessionItems[nameof(Device)] = session.Device;
                    connection.ReasonCode = MqttConnectReasonCode.Success;
                }
                finally
                {
                    MqttAuthDatabaseGate.Release();
                }
            }
            catch (Exception ex)
            {
                connection.ReasonCode = MqttConnectReasonCode.ServerUnavailable;
                _logger.LogWarning("MQTT authentication unavailable. ErrorType={ErrorType}", ex.GetType().Name);
            }
        }
    }
}
