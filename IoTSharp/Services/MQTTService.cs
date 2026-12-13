using IoTSharp.EventBus;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet.Server;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace IoTSharp.Services
{
    public class MQTTService
    {
        private readonly ILogger _logger;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly MqttServer _serverEx;
        private readonly IPublisher _queue;
        private readonly FlowRuleProcessor _flowRuleProcessor;
        private readonly IMemoryCache _mqttAuthCache;
        private readonly ConcurrentDictionary<string, Device> _mqttAuthIndex = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _mqttProductTokenIndex = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Guid, MqttConnectState> _connectStates = new();
        private readonly Channel<DeviceConnectStatus> _connectStatusQueue;
        private DateTime _connectStatusPublishPausedUntil = DateTime.MinValue;
        private readonly MqttClientSetting _mcsetting;
        private static readonly TimeSpan MqttAuthCacheExpiration = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan MqttAuthFailureCacheExpiration = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MqttAuthDatabaseWaitTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MqttAuthDatabaseBusyTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan MqttAuthIndexRefreshInterval = TimeSpan.FromMinutes(5);

        private const string CertificateSessionKey = "DeviceCertificateThumbprint";
        internal const string CertificateAuthenticationAction = "AuthenticateDeviceCertificate";
        private static readonly TimeSpan MqttDisconnectGracePeriod = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan MqttConnectStatusPublishFailureBackoff = TimeSpan.FromSeconds(30);
        private static readonly SemaphoreSlim MqttAuthDatabaseGate = new(4, 4);
        private static readonly SemaphoreSlim MqttAuthIndexRefreshGate = new(1, 1);
        private volatile bool _mqttAuthIndexLoaded;
        private DateTime _mqttAuthIndexLoadedAt = DateTime.MinValue;

        public MQTTService(ILogger<MQTTService> logger, IServiceScopeFactory scopeFactor, MqttServer serverEx
           , IOptions<AppSettings> options, IPublisher queue, FlowRuleProcessor flowRuleProcessor, IMemoryCache mqttAuthCache
            )
        {
            _mcsetting = options.Value.MqttClient;
            _logger = logger;
            _scopeFactor = scopeFactor;
            _serverEx = serverEx;
            _queue = queue;
            _flowRuleProcessor = flowRuleProcessor;
            _mqttAuthCache = mqttAuthCache;
            _connectStatusQueue = Channel.CreateBounded<DeviceConnectStatus>(new BoundedChannelOptions(10000)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _ = Task.Run(ProcessConnectStatusQueueAsync);
            _ = Task.Run(() => RefreshMqttAuthIndexAsync());
        }

        private static long clients = 0;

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
            _logger.LogDebug("MQTT client connected. ClientId={ClientId}, Endpoint={Endpoint}, UserName={UserName}", e.ClientId, e.RemoteEndPoint.ToString(), e.UserName);
            clients++;
            return Task.CompletedTask;
        }

        private static DateTime uptime = DateTime.MinValue;

        private static Device CloneMqttSessionDevice(Device device)
        {
            return new Device
            {
                Id = device.Id,
                Name = device.Name,
                DeviceType = device.DeviceType,
                Timeout = device.Timeout,
                Deleted = device.Deleted
            };
        }

        private static string BuildMqttAuthCacheKey(string clientId, string userName, string password)
        {
            var source = $"{clientId}:{userName}:{password}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
            return $"mqtt_auth:{hash}";
        }

        private static string BuildMqttAuthIndexKey(IdentityType identityType, string identityId, string identityValue)
        {
            var source = $"{identityType}:{identityId}:{identityValue}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
            return $"mqtt_auth_index:{hash}";
        }

        private static string BuildProductTokenIndexKey(string ProductToken)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ProductToken)));
            return $"mqtt_product_token:{hash}";
        }

        private static IEnumerable<string> BuildMqttAuthIndexKeys(string userName, string password)
        {
            if (!string.IsNullOrEmpty(userName))
            {
                yield return BuildMqttAuthIndexKey(IdentityType.AccessToken, userName, string.Empty);
                if (!string.IsNullOrEmpty(password))
                {
                    yield return BuildMqttAuthIndexKey(IdentityType.DevicePassword, userName, password);
                    yield return BuildMqttAuthIndexKey(IdentityType.ProductToken, userName, password);
                }
            }

        }

        private sealed class MqttAuthCacheEntry
        {
            public bool Succeeded { get; init; }

            public Device Device { get; init; }
        }

        private sealed class MqttConnectState
        {
            public ConnectStatus? PublishedStatus { get; set; }

            public bool DisconnectPending { get; set; }

            public long Version { get; set; }
        }

        private void AddDeviceIdentityToMqttAuthIndex(DeviceIdentity identity)
        {
            if (identity?.Device == null || identity.Device.Deleted || identity.IdentityType == IdentityType.X509Certificate)
            {
                return;
            }

            var identityValue = identity.IdentityType == IdentityType.DevicePassword || identity.IdentityType == IdentityType.ProductToken
                ? identity.IdentityValue
                : string.Empty;
            _mqttAuthIndex[BuildMqttAuthIndexKey(identity.IdentityType, identity.IdentityId, identityValue)] = CloneMqttSessionDevice(identity.Device);
        }

        private async Task<bool> RefreshMqttAuthIndexAsync(bool waitForCurrentRefresh = false)
        {
            var acquired = waitForCurrentRefresh
                ? await MqttAuthIndexRefreshGate.WaitAsync(MqttAuthDatabaseWaitTimeout)
                : await MqttAuthIndexRefreshGate.WaitAsync(0);
            if (!acquired)
            {
                return false;
            }

            try
            {
                if (_mqttAuthIndexLoaded && DateTime.UtcNow - _mqttAuthIndexLoadedAt < MqttAuthIndexRefreshInterval)
                {
                    return true;
                }

                using var scope = _scopeFactor.CreateScope();
                using var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var identities = await dbContext.DeviceIdentities
                    .AsNoTracking()
                    .Include(d => d.Device)
                    .Where(d => d.Device != null && !d.Device.Deleted && d.IdentityType != IdentityType.X509Certificate)
                    .ToListAsync();
                var nextIndex = new ConcurrentDictionary<string, Device>(StringComparer.Ordinal);
                foreach (var identity in identities)
                {
                    var identityValue = identity.IdentityType == IdentityType.DevicePassword || identity.IdentityType == IdentityType.ProductToken
                        ? identity.IdentityValue
                        : string.Empty;
                    nextIndex[BuildMqttAuthIndexKey(identity.IdentityType, identity.IdentityId, identityValue)] = CloneMqttSessionDevice(identity.Device);
                }

                try
                {
                    var Products = await dbContext.Products
                        .AsNoTracking()
                        .Where(p => !p.Deleted && p.ProductToken != null)
                        .Select(p => new { p.Id, p.ProductToken, p.DefaultIdentityType })
                        .ToListAsync();

                    var ProductTokenById = Products
                        .Where(p => !string.IsNullOrEmpty(p.ProductToken)
                            && (p.DefaultIdentityType == IdentityType.ProductToken || p.DefaultIdentityType == IdentityType.DevicePassword))
                        .ToDictionary(p => p.Id, p => p.ProductToken);

                    var nextProductTokenIndex = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
                    foreach (var ProductToken in ProductTokenById.Values)
                    {
                        nextProductTokenIndex[BuildProductTokenIndexKey(ProductToken)] = 0;
                    }

                    if (ProductTokenById.Count > 0)
                    {
                        var devices = await dbContext.Device
                            .AsNoTracking()
                            .Where(d => !d.Deleted)
                            .Select(d => new
                            {
                                d.Id,
                                d.Name,
                                d.DeviceType,
                                d.Timeout,
                                d.Deleted,
                                ProductId = d.Product == null ? null : (Guid?)d.Product.Id
                            })
                            .ToListAsync();

                        foreach (var device in devices)
                        {
                            if (device.ProductId.HasValue
                                && !string.IsNullOrEmpty(device.Name)
                                && ProductTokenById.TryGetValue(device.ProductId.Value, out var ProductToken))
                            {
                                nextIndex[BuildMqttAuthIndexKey(IdentityType.ProductToken, device.Name, ProductToken)] = new Device
                                {
                                    Id = device.Id,
                                    Name = device.Name,
                                    DeviceType = device.DeviceType,
                                    Timeout = device.Timeout,
                                    Deleted = device.Deleted
                                };
                            }
                        }
                    }

                    _mqttProductTokenIndex.Clear();
                    foreach (var item in nextProductTokenIndex)
                    {
                        _mqttProductTokenIndex[item.Key] = item.Value;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "MQTT Product auth index refresh skipped.");
                }

                _mqttAuthIndex.Clear();
                foreach (var item in nextIndex)
                {
                    _mqttAuthIndex[item.Key] = item.Value;
                }

                _mqttAuthIndexLoaded = true;
                _mqttAuthIndexLoadedAt = DateTime.UtcNow;
                _logger.LogInformation("MQTT auth index refreshed. Count={Count}", _mqttAuthIndex.Count);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MQTT auth index refresh failed.");
                return false;
            }
            finally
            {
                MqttAuthIndexRefreshGate.Release();
            }
        }

        private async Task<bool> EnsureMqttAuthIndexLoadedAsync()
        {
            if (_mqttAuthIndexLoaded && DateTime.UtcNow - _mqttAuthIndexLoadedAt < MqttAuthIndexRefreshInterval)
            {
                return true;
            }

            return await RefreshMqttAuthIndexAsync(waitForCurrentRefresh: true);
        }

        private bool TryAcceptFromMqttAuthIndex(ValidatingConnectionEventArgs e, string userName, string password)
        {
            foreach (var indexKey in BuildMqttAuthIndexKeys(userName, password))
            {
                if (_mqttAuthIndex.TryGetValue(indexKey, out var device) && device != null && !device.Deleted)
                {
                    AcceptConnection(e, device, userName, e.RemoteEndPoint.ToString());
                    return true;
                }
            }

            return false;
        }

        private bool IsKnownProductToken(string password)
        {
            return !string.IsNullOrEmpty(password)
                && _mqttProductTokenIndex.ContainsKey(BuildProductTokenIndexKey(password));
        }

        private void CacheSuccessfulAuth(string key, Device device)
        {
            _mqttAuthCache.Set(key, new MqttAuthCacheEntry
            {
                Succeeded = true,
                Device = CloneMqttSessionDevice(device)
            }, MqttAuthCacheExpiration);
        }

        private void CacheFailedAuth(string key)
        {
            _mqttAuthCache.Set(key, new MqttAuthCacheEntry { Succeeded = false }, MqttAuthFailureCacheExpiration);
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

        private void AcceptConnection(ValidatingConnectionEventArgs e, Device device, string userName, string endpoint)
        {
            var sessionDevice = CloneMqttSessionDevice(device);
            e.SessionItems[nameof(Device)] = sessionDevice;
            e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
            if (e.ClientCertificate == null)
            {
                CacheSuccessfulAuth(BuildMqttAuthCacheKey(e.ClientId, e.UserName, e.Password), sessionDevice);
            }
            QueueConnectStatus(sessionDevice.Id, ConnectStatus.Connected);
            _logger.LogDebug("MQTT device accepted. DeviceName={DeviceName}, DeviceId={DeviceId}, UserName={UserName}, Endpoint={Endpoint}", sessionDevice.Name, sessionDevice.Id, userName, endpoint);
        }

        internal Task Server_Started(EventArgs e)
        {
            _logger.LogInformation($"MqttServer is  started");
            uptime = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        internal Task Server_Stopped(EventArgs e)
        {
            _logger.LogInformation($"Server is stopped");
            return Task.CompletedTask;
        }

        private async Task<Device> FoundDevice(string clientid)
        {
            Device device = null;
            var clients = await _serverEx.GetClientsAsync();
            var client = clients.FirstOrDefault(c => c.Id == clientid);
            if (client != null)
            {
                device = client.Session.Items[nameof(Device)] as Device;
                if (device == null)
                {
                    if (clientid != _mcsetting.MqttBroker)
                    {
                        _logger.LogWarning($"未能找到客户端{clientid}回话附加的设备信息，现在断开此链接。 ");
                        await client.DisconnectAsync();
                    }
                }
            }
            else
            {
                _logger.LogWarning($"未能找到客户端{clientid}上下文信息");
            }
            return device;
        }

        internal async Task Server_ClientDisconnected(ClientDisconnectedEventArgs args)
        {
            try
            {
                var dev = args.SessionItems[nameof(Device)] as Device;
                if (dev != null)
                {
                    QueueConnectStatus(dev.Id, ConnectStatus.Disconnected);
                }
                else
                {
                    _logger.LogDebug($"Server_ClientDisconnected ClientId:{args.ClientId} DisconnectType:{args.DisconnectType}, 未能在缓存中找到");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Server_ClientDisconnected ClientId:{args.ClientId} DisconnectType:{args.DisconnectType},{ex.Message}");
            }
        }

        private long Subscribed;

        internal Task Server_ClientSubscribedTopic(ClientSubscribedTopicEventArgs e)
        {
            _logger.LogDebug($"Client [{e.ClientId}] subscribed [{e.TopicFilter}]");

            if (e.TopicFilter.Topic.StartsWith("$SYS/"))
            {
            }
            if (e.TopicFilter.Topic.StartsWith("devices/telemetry", StringComparison.OrdinalIgnoreCase))
            {
            }
            else
            {
                Subscribed++;
            }
            return Task.CompletedTask;
        }

        internal Task Server_ClientUnsubscribedTopic(ClientUnsubscribedTopicEventArgs e)
        {
            _logger.LogDebug($"Client [{e.ClientId}] unsubscribed[{e.TopicFilter}]");
            if (!e.TopicFilter.StartsWith("$SYS/"))
            {
                Subscribed--;
            }
            return Task.CompletedTask;
        }

        /// <summary>使用已提交的设备身份核验本次 TLS 客户端证书并记录认证时间。</summary>
        private async Task ValidateDeviceCertificateAsync(ValidatingConnectionEventArgs connection)
        {
            if (!await MqttAuthDatabaseGate.WaitAsync(MqttAuthDatabaseBusyTimeout))
            {
                connection.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ServerUnavailable;
                return;
            }

            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                using var scope = _scopeFactor.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var thumbprint = connection.ClientCertificate.Thumbprint;
                var match = await context.DeviceIdentities.AsNoTracking()
                    .Include(identity => identity.Device)
                    .FirstOrDefaultAsync(identity => identity.IdentityType == IdentityType.X509Certificate
                        && identity.IdentityId == thumbprint && !identity.Device.Deleted, deadline.Token);
                if (match == null || !DeviceCertificateStore.TryRead(match.IdentityValue, out var certificate)
                    || DeviceCertificateStore.IsRevoked(certificate))
                {
                    connection.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }

                var device = match.Device;
                context.AuditLog.Add(new AuditLog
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
                await context.SaveChangesAsync(deadline.Token);
                connection.SessionItems[CertificateSessionKey] = thumbprint;
                AcceptConnection(connection, device, connection.UserName, connection.RemoteEndPoint.ToString());
            }
            finally
            {
                MqttAuthDatabaseGate.Release();
            }
        }

        internal async Task Server_ClientConnectionValidator(ValidatingConnectionEventArgs e)
        {
            try
            {
                var obj = e;
                if (e.ClientCertificate != null)
                {
                    await ValidateDeviceCertificateAsync(e);
                    return;
                }
                e.SessionItems.Remove(CertificateSessionKey);

                // jy 特殊处理 ::1
                var isLoopback = false;
                if (obj.RemoteEndPoint.ToString().StartsWith("::1") == true)
                {
                    isLoopback = true;
                }
                else
                {
                    Uri uri = new Uri("mqtt://" + obj.RemoteEndPoint.ToString());
                    isLoopback = uri.IsLoopback;
                }

                if (isLoopback && !string.IsNullOrEmpty(e.ClientId) && e.ClientId == _mcsetting.MqttBroker && !string.IsNullOrEmpty(e.UserName))
                {
                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
                    return;
                }

                _logger.LogDebug(
                    "MQTT validating connection. ClientId={ClientId}, Endpoint={Endpoint}, Username={Username}, PasswordProvided={PasswordProvided}",
                    obj.ClientId,
                    obj.RemoteEndPoint.ToString(),
                    obj.UserName,
                    !string.IsNullOrEmpty(obj.Password));

                var authCacheKey = BuildMqttAuthCacheKey(obj.ClientId, obj.UserName, obj.Password);
                if (_mqttAuthCache.TryGetValue<MqttAuthCacheEntry>(authCacheKey, out var authCache))
                {
                    if (authCache?.Succeeded == true && authCache.Device != null && !authCache.Device.Deleted)
                    {
                        e.SessionItems.Add(nameof(Device), authCache.Device);
                        e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
                        QueueConnectStatus(authCache.Device.Id, ConnectStatus.Connected);
                        return;
                    }

                    if (authCache?.Succeeded == false)
                    {
                        e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                        return;
                    }
                }

                var authIndexReady = await EnsureMqttAuthIndexLoadedAsync();
                if (TryAcceptFromMqttAuthIndex(e, obj.UserName, obj.Password))
                {
                    return;
                }

                if (!authIndexReady)
                {
                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ServerUnavailable;
                    e.ReasonString = "MQTT authentication index is loading. Please retry later.";
                    _logger.LogDebug("MQTT authentication index is not ready. ClientId={ClientId}, Endpoint={Endpoint}", obj.ClientId, obj.RemoteEndPoint.ToString());
                    return;
                }

                if (!IsKnownProductToken(obj.Password))
                {
                    CacheFailedAuth(authCacheKey);
                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                    _logger.LogDebug("MQTT authentication rejected by loaded index. ClientId={ClientId}, Endpoint={Endpoint}", obj.ClientId, obj.RemoteEndPoint.ToString());
                    return;
                }

                if (!await MqttAuthDatabaseGate.WaitAsync(MqttAuthDatabaseBusyTimeout))
                {
                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ServerUnavailable;
                    e.ReasonString = "MQTT authentication is busy. Please retry later.";
                    _logger.LogWarning("MQTT authentication database gate timed out. ClientId={ClientId}, Endpoint={Endpoint}", obj.ClientId, obj.RemoteEndPoint.ToString());
                    return;
                }

                try
                {
                    using (var scope = _scopeFactor.CreateScope())
                    using (var _dbContextcv = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>())
                    {
                        var mcr = _dbContextcv.DeviceIdentities.Include(d => d.Device).FirstOrDefault(mc =>
                            !mc.Device.Deleted && ((mc.IdentityType == IdentityType.AccessToken && mc.IdentityId == obj.UserName)
                            || ((mc.IdentityType == IdentityType.DevicePassword || mc.IdentityType == IdentityType.ProductToken)
                                && mc.IdentityId == obj.UserName && mc.IdentityValue == obj.Password)));
                        if (mcr != null)
                        {
                            try
                            {
                                AddDeviceIdentityToMqttAuthIndex(mcr);
                                AcceptConnection(e, mcr.Device, obj.UserName, obj.RemoteEndPoint.ToString());
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "ConnectionRefusedServerUnavailable {0}", ex.Message);
                                e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ServerUnavailable;
                            }
                        }
                        else
                        {
                            var ak = !string.IsNullOrEmpty(obj.Password)
                                ? _dbContextcv.Products.Include(ak => ak.Customer).Include(ak => ak.Tenant).Include(ak => ak.Devices).FirstOrDefault(ak => ak.ProductToken == obj.Password && ak.ProductToken != null && ak.Deleted == false)
                                : null;
                            if (ak != null)
                            {
                                Device createdDevice = null;
                                var existingDevice = ak.Devices.FirstOrDefault(d => d.Name == obj.UserName && d.Deleted == false);
                                if (existingDevice == null)
                                {
                                    createdDevice = new Device() { Name = obj.UserName, DeviceType = ak.DefaultDeviceType, Timeout = ak.DefaultTimeout };
                                    createdDevice.Tenant = ak.Tenant;
                                    createdDevice.Customer = ak.Customer;
                                    _dbContextcv.Device.Add(createdDevice);
                                    _dbContextcv.AfterCreateDevice(createdDevice, ak.Id);
                                    _dbContextcv.EnsureDeviceIdentity(createdDevice, IdentityType.ProductToken, ak);
                                    _dbContextcv.SaveChanges();
                                }

                                var mcp = existingDevice ?? createdDevice;
                                if (mcp != null)
                                {
                                    _mqttAuthIndex[BuildMqttAuthIndexKey(IdentityType.ProductToken, obj.UserName, obj.Password)] = CloneMqttSessionDevice(mcp);
                                    AcceptConnection(e, mcp, obj.UserName, obj.RemoteEndPoint.ToString());
                                    _logger.LogDebug("Product device accepted. ProductName={ProductName}, DeviceName={DeviceName}, DeviceId={DeviceId}, ClientName={ClientName}, Endpoint={Endpoint}", ak.Name, mcp.Name, mcp.Id, obj.UserName, obj.RemoteEndPoint.ToString());
                                }
                                else
                                {
                                    CacheFailedAuth(authCacheKey);
                                    e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                                    _logger.LogInformation($"Bad device name or ProductToken {obj.UserName},connection {obj.RemoteEndPoint.ToString()} refused");
                                }
                            }
                            else
                            {
                                CacheFailedAuth(authCacheKey);
                                e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                                _logger.LogInformation($"Bad username or password {obj.UserName},connection {obj.RemoteEndPoint.ToString()} refused");
                            }
                        }
                    }
                }
                finally
                {
                    MqttAuthDatabaseGate.Release();
                }
            }
            catch (Exception ex)
            {
                e.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ImplementationSpecificError;
                e.ReasonString = ex.Message;
                _logger.LogError(ex, "ImplementationSpecificError {0}", ex.Message);
            }
        }
    }
}
