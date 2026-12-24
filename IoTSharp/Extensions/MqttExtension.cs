using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using MQTTnet.AspNetCore;
using IoTSharp.Services;
using IoTSharp.Services.MQTTControllers;
using MQTTnet.Server;
using System.Security.Cryptography.X509Certificates;
using MQTTnet;
using MQTTnet.AspNetCore.Routing;
using IoTSharp.Data;
using IoTSharp.Extensions;
using IoTSharp.Contracts;
using System.Net;
using System.Net.Sockets;
using MQTTnet.Protocol;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IoTSharp
{
    public static class MqttExtension
    {
        public const string ServerSenderClientId = "iotsharp-server";
        private const string JsonContentType = "application/json";
        private const string TextContentType = "text/plain; charset=utf-8";
        private const string BinaryContentType = "application/octet-stream";
        private static readonly Type[] MqttControllerTypes = new[]
        {
            typeof(AlarmController),
            typeof(AttributesController),
            typeof(DataController),
            typeof(GatewayController),
            typeof(RpcController),
            typeof(TelemetryController),
            typeof(V1GatewayController)
        };

        public static void AddIoTSharpMqttServer(this IServiceCollection services, MqttBrokerSetting broker)
        {
            services.AddMqttControllers(MqttControllerTypes, options =>
            {
                options.WithJsonSerializerOptions(new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    NumberHandling = JsonNumberHandling.AllowReadingFromString
                });
                options.WithDefaultPayloadContentType(JsonContentType);
                options.WithDefaultPayloadFormatter("json");
                options.WithCaseSensitiveTopicMatching();
            });
            services.AddSingleton<MqttServer>();
            services.AddSingleton<MQTTService>();
            services.AddSingleton<MqttBrokerAuthorization>();
            services.AddMqttTcpServerAdapter();
            services.AddHostedMqttServerWithServices(options =>
            {
                if (!IPAddress.TryParse(broker.BindAddress, out var bindAddress))
                {
                    throw new InvalidOperationException($"Invalid MQTT bind address: {broker.BindAddress}");
                }

                var ipv4BindAddress = bindAddress.AddressFamily == AddressFamily.InterNetwork
                    ? bindAddress
                    : IPAddress.None;
                var ipv6BindAddress = bindAddress.AddressFamily == AddressFamily.InterNetworkV6
                    ? bindAddress
                    : bindAddress.Equals(IPAddress.Any)
                        ? IPAddress.IPv6Any
                        : IPAddress.None;
                options.WithDefaultEndpoint()
                    .WithDefaultEndpointBoundIPAddress(ipv4BindAddress)
                    .WithDefaultEndpointBoundIPV6Address(ipv6BindAddress)
                    .WithDefaultEndpointPort(broker.Port);
                if (broker.EnableTls && broker.BrokerCertificate is { } serverCertificate)
                {
                    options.WithEncryptedEndpoint()
                        .WithEncryptedEndpointBoundIPAddress(ipv4BindAddress)
                        .WithEncryptedEndpointBoundIPV6Address(ipv6BindAddress)
                        .WithEncryptedEndpointPort(broker.TlsPort)
                        .WithEncryptionCertificate(serverCertificate)
                        .WithEncryptionSslProtocol(broker.SslProtocol)
                        .WithClientCertificate((_, certificate, _, _) =>
                            certificate is X509Certificate2 clientCertificate && ValidateDeviceCertificateChain(clientCertificate, broker.CACertificate));
                }
                else
                {
                    options.WithoutEncryptedEndpoint();
                }
                options.WithDefaultCommunicationTimeout(TimeSpan.FromSeconds(5));
                options.Build();
            }).AddMqttConnectionHandler()
                    .AddConnections();
            services.AddMqttWebSocketServerAdapter();
        }

        /// <summary>验证设备证书用途、有效期和平台私有信任链。</summary>
        internal static bool ValidateDeviceCertificateChain(X509Certificate2 certificate, X509Certificate2 authority)
        {
            if (authority == null || certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority))
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(authority);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.2"));
            return chain.Build(certificate);
        }

        public static void UseIotSharpMqttServer(this IApplicationBuilder app)
        {
            var mqttEvents = app.ApplicationServices.GetRequiredService<MQTTService>();
            var authorization = app.ApplicationServices.GetRequiredService<MqttBrokerAuthorization>();
            app.UseMqttServer(server =>
            {
                server.WithAttributeRouting(app.ApplicationServices, authorization, allowUnmatchedRoutes: false);
                server.ValidatingConnectionAsync += mqttEvents.Server_ClientConnectionValidator;
                server.ClientConnectedAsync += mqttEvents.Server_ClientConnectedAsync;
                server.ClientDisconnectedAsync += mqttEvents.Server_ClientDisconnected;
                server.InterceptingSubscriptionAsync += authorization.SubscribeAsync;
                server.InterceptingPublishAsync += authorization.PublishAsync;
                server.InterceptingInboundPacketAsync += authorization.ScopeUnsubscribeAsync;
                server.InterceptingOutboundPacketAsync += authorization.DeliverAsync;
            });
        }



        public static Dictionary<string, object> ConvertPayloadToDictionary(this MqttApplicationMessage msg)
        {
            return JsonNodeParser.ParseNode(msg.ConvertPayloadToString() ?? "{}")?.ToDictionary();
        }

        public static List<T> ConvertPayloadToList<T>(this MqttApplicationMessage msg)
        {
            var str = msg.ConvertPayloadToString() ?? "[]";
            return System.Text.Json.JsonSerializer.Deserialize<List<T>>(str);
        }

        public static KeyValuePair<string, object> AttributeToKeyValue(this AttributeLatest item)
        {
            KeyValuePair<string, object> kv;
            switch (item.Type)
            {
                case DataType.Boolean:
                    kv = new(item.KeyName, item.Value_Boolean);
                    break;
                case DataType.String:
                    kv = new(item.KeyName, item.Value_String);
                    break;

                case DataType.Long:
                    kv = new(item.KeyName, item.Value_Long);
                    break;

                case DataType.Double:
                    kv = new(item.KeyName, item.Value_Double);
                    break;

                case DataType.Json:
                    kv = new(item.KeyName, JsonObjectSerializer.DeserializeUntyped(item.Value_Json));
                    break;

                case DataType.XML:
                    kv = new(item.KeyName, item.Value_XML);
                    break;

                case DataType.Binary:
                    kv = new(item.KeyName, item.Value_Binary);
                    break;

                case DataType.DateTime:
                    kv = new(item.KeyName, item.Value_DateTime);
                    break;

                default:
                    kv = new(item.KeyName, item.Value_Json);
                    break;
            }
            return kv;
        }

        /// <summary>
        /// 解析 MQTT v5 response topic；旧客户端未提供时回退到 IoTSharp 既有响应 topic。
        /// </summary>
        /// <param name="requestContext">当前 MQTT 请求上下文。</param>
        /// <param name="fallbackTopic">兼容 MQTT 3.x 或旧协议的响应 topic。</param>
        /// <returns>最终使用的响应 topic。</returns>
        public static string ResolveResponseTopic(this MqttRequestContext requestContext, string fallbackTopic)
        {
            if (!string.IsNullOrWhiteSpace(requestContext?.ResponseTopic))
            {
                return requestContext.ResponseTopic;
            }

            return fallbackTopic;
        }

        /// <summary>
        /// 通过 MQTTnet server 注入 JSON 响应消息，按 broker 订阅关系投递。
        /// </summary>
        /// <typeparam name="T">响应 payload 类型。</typeparam>
        /// <param name="mqtt">MQTT server。</param>
        /// <param name="senderClientId">服务端注入消息使用的发送方 client id。</param>
        /// <param name="topic">响应 topic。</param>
        /// <param name="payload">响应对象。</param>
        /// <param name="requestContext">可选请求上下文，用于沿用 QoS、correlation data 等 MQTT v5 元数据。</param>
        /// <param name="contentType">响应 content type。</param>
        public static async Task PublishAsync<T>(this MqttServer mqtt, string senderClientId, string topic, T payload, MqttRequestContext requestContext = null, string contentType = JsonContentType) where T : class
        {
            var message = BuildApplicationMessage(topic, JsonSerializer.SerializeToUtf8Bytes(payload), requestContext, contentType);
            await mqtt.PublishAsync(senderClientId, message);
        }

        /// <summary>
        /// 通过 MQTTnet server 注入文本响应消息，按 broker 订阅关系投递。
        /// </summary>
        /// <param name="mqtt">MQTT server。</param>
        /// <param name="senderClientId">服务端注入消息使用的发送方 client id。</param>
        /// <param name="topic">响应 topic。</param>
        /// <param name="payload">响应文本。</param>
        /// <param name="requestContext">可选请求上下文，用于沿用 QoS、correlation data 等 MQTT v5 元数据。</param>
        /// <param name="contentType">响应 content type。</param>
        public static async Task PublishAsync(this MqttServer mqtt, string senderClientId, string topic, string payload, MqttRequestContext requestContext = null, string contentType = TextContentType)
        {
            var message = BuildApplicationMessage(topic, Encoding.UTF8.GetBytes(payload ?? string.Empty), requestContext, contentType);
            await mqtt.PublishAsync(senderClientId, message);
        }

        /// <summary>
        /// 通过 MQTTnet server 注入二进制响应消息，按 broker 订阅关系投递。
        /// </summary>
        /// <param name="mqtt">MQTT server。</param>
        /// <param name="senderClientId">服务端注入消息使用的发送方 client id。</param>
        /// <param name="topic">响应 topic。</param>
        /// <param name="payload">响应二进制内容。</param>
        /// <param name="requestContext">可选请求上下文，用于沿用 QoS、correlation data 等 MQTT v5 元数据。</param>
        /// <param name="contentType">响应 content type。</param>
        public static async Task PublishAsync(this MqttServer mqtt, string senderClientId, string topic, byte[] payload, MqttRequestContext requestContext = null, string contentType = BinaryContentType)
        {
            var message = BuildApplicationMessage(topic, payload ?? Array.Empty<byte>(), requestContext, contentType);
            await mqtt.PublishAsync(senderClientId, message);
        }

        /// <summary>
        /// 通过 MQTTnet server 官方注入入口发布消息，避免直接操作客户端 session 队列。
        /// </summary>
        /// <param name="mqtt">MQTT server。</param>
        /// <param name="senderClientId">服务端注入消息使用的发送方 client id。</param>
        /// <param name="message">要注入 broker 的消息。</param>
        public static async Task PublishAsync(this MqttServer mqtt, string senderClientId, MqttApplicationMessage message)
        {
            if (mqtt == null)
            {
                throw new ArgumentNullException(nameof(mqtt));
            }

            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            var injectedMessage = new InjectedMqttApplicationMessage(message)
            {
                SenderClientId = string.IsNullOrWhiteSpace(senderClientId) ? ServerSenderClientId : senderClientId,
                SenderUserName = ServerSenderClientId
            };
            await mqtt.InjectApplicationMessage(injectedMessage);
        }

        private static MqttApplicationMessage BuildApplicationMessage(
            string topic,
            byte[] payload,
            MqttRequestContext requestContext,
            string contentType)
        {
            var builder = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload ?? Array.Empty<byte>())
                .WithQualityOfServiceLevel(requestContext?.QualityOfServiceLevel ?? MqttQualityOfServiceLevel.AtMostOnce);

            if (!string.IsNullOrWhiteSpace(contentType))
            {
                builder.WithContentType(contentType);
            }

            if (requestContext?.CorrelationData is { Length: > 0 } correlationData)
            {
                builder.WithCorrelationData(correlationData);
            }

            return builder.Build();
        }

        public static void AddMqttClient(this IServiceCollection services, MqttClientSetting setting)
        {
            services.AddTransient(options => new MqttClientOptionsBuilder()
                                     .WithClientId(setting.MqttBroker)
                                     .WithTcpServer((setting.MqttBroker == "built-in" || string.IsNullOrEmpty(setting.MqttBroker)) ? "127.0.0.1" : setting.MqttBroker, setting.Port)
                                     .WithCredentials(setting.UserName, setting.Password)
                                     .WithCleanSession()
                                     .Build());
        }
    }
}
