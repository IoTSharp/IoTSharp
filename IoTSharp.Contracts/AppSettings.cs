
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;

namespace IoTSharp.Contracts
{
    public enum TelemetryStorage
    {
        SingleTable,
        Sharding,
        Taos,
        InfluxDB,
        PinusDB,
        TimescaleDB,
        IoTDB,
        SonnetDB
    }
    public enum EventBusStore
    {
        PostgreSql,
        MongoDB,
        InMemory,
        LiteDB,
        MySql,
        SqlServer
    }
    public enum EventBusMQ
    {
        RabbitMQ,
        Kafka,
        InMemory,
        NATS,
        Pulsar,
        RedisStreams,
        AmazonSQS,
        AzureServiceBus,
        SonnetMQ
    }
    public enum CachingUseIn
    {
        InMemory,
        Redis,
        LiteDB,
        SQlite,
        SonnetDB
    }
    public enum EventBusFramework
    {
        CAP,
        SonnetMQ,
    }
    public class AppSettings
    {
        public string? JwtKey { get; set; }
        public string? JwtIssuer { get; set; }
        public string? JwtAudience { get; set; }
        public double JwtExpireHours { get; set; }

        /// <summary>
        /// 允许跨域访问 API 的来源列表。空列表表示拒绝跨域请求。
        /// </summary>
        public string[] AllowedCorsOrigins { get; set; } = Array.Empty<string>();

        /// <summary>
        /// 是否在生产环境公开 Swagger 文档和界面。
        /// </summary>
        public bool EnableSwagger { get; set; }

        /// <summary>仅在需要系统管理员检查消息时开放 CAP 管理界面。</summary>
        public bool EnableCapDashboard { get; set; }

        /// <summary>按节点 ID 绑定的宿主脚本审批值，格式为小写引擎名、冒号及源码 UTF-8 SHA-256。</summary>
        public Dictionary<Guid, string> ApprovedRuleScripts { get; set; } = new();

        [DefaultValue(EventBusFramework.CAP)]
        public EventBusFramework EventBus { get; set; } = EventBusFramework.CAP;
        /// <summary>
        /// Broker settings
        /// </summary>
        public MqttBrokerSetting MqttBroker { get; set; } = new MqttBrokerSetting();
        /// <summary>
        /// mqtt client settings
        /// </summary>
        public MqttClientSetting MqttClient { get; set; } = new MqttClientSetting() { MqttBroker = "built-in", UserName = Guid.NewGuid().ToString(), Password = Guid.NewGuid().ToString(), Port = 1883 };
        public Dictionary<string, string>? ConnectionStrings { get; set; }

        public ModBusServerSetting ModBusServer { get; set; } = new ModBusServerSetting();

        public TelemetryStorage TelemetryStorage { get; set; } = TelemetryStorage.SingleTable;


        public EventBusStore EventBusStore { get; set; } = EventBusStore.InMemory;
        public EventBusMQ EventBusMQ { get; set; } = EventBusMQ.InMemory;
        public int ConsumerThreadCount { get; set; } = Environment.ProcessorCount;
        public int DbContextPoolSize { get; set; } = 128;
        public CachingUseIn CachingUseIn { get; set; } = CachingUseIn.InMemory;
        public string? CachingUseRedisHosts { get; set; }
        public string? CachingUseSonnetDBConnectionString { get; set; }
        public string CachingUseSonnetDBKeyspace { get; set; } = "cache";
        public string CachingUseSonnetDBNamespace { get; set; } = "iotsharp";
        //public DiscoveryOptions Discovery { get; set; } = null;
        public int SucceedMessageExpiredAfter { get; set; } = 3600 * 6;
        public DataBaseType DataBase { get; set; } = DataBaseType.PostgreSql;
        public int RuleCachingExpiration { get; set; } = 60;

        /// <summary>显式启用 SonnetMQ 绑定预查的并行只读。保留逐批核实，不跨批缓存无规则结论。</summary>
        public bool ParallelRulePrecheck { get; set; }
        public ShardingByDateMode ShardingByDateMode { get; set; } = ShardingByDateMode.PerMonth;

        private DateTime shardingBeginTime;
        public DateTime ShardingBeginTime
        {
            get
            {
                //shardingBeginTime没值时给默认值
                if (shardingBeginTime == DateTime.MinValue || shardingBeginTime.Year <= 1970)
                {
                    switch (ShardingByDateMode)
                    {
                        case ShardingByDateMode.PerMinute:
                            shardingBeginTime = DateTime.UtcNow.AddMinutes(-5);
                            break;
                        case ShardingByDateMode.PerHour:
                            shardingBeginTime = DateTime.UtcNow.AddHours(-1);
                            break;
                        case ShardingByDateMode.PerDay:
                            shardingBeginTime = DateTime.UtcNow.AddDays(-1).Date;
                            break;
                        case ShardingByDateMode.PerMonth:
                            shardingBeginTime = DateTime.UtcNow.AddMonths(-1).Date;
                            break;
                        case ShardingByDateMode.PerYear:
                            shardingBeginTime = DateTime.UtcNow.AddYears(-1).Date;
                            break;
                        default:
                            shardingBeginTime = DateTime.UtcNow.Date;
                            break;
                    }
                }
                return shardingBeginTime;
            }
            set
            {
                shardingBeginTime = value;
            }

        }

        public string? RootKey { get; set; }
    }
    public enum ShardingByDateMode
    {
        //
        // 摘要:
        //     每分钟
        PerMinute,
        //
        // 摘要:
        //     每小时
        PerHour,
        //
        // 摘要:
        //     每天
        PerDay,
        //
        // 摘要:
        //     每月
        PerMonth,
        //
        // 摘要:
        //     每年
        PerYear
    }
    public class ModBusServerSetting
    {
        public int Port { get; set; } = 502;
        public int TimeOut { get; set; } = 120000;
    }
    public class MqttClientSetting
    {
        /// <summary>
        /// built-in or IP、HostName
        /// </summary>
        public string? MqttBroker { get; set; }
        public string? UserName { get; set; }
        public string? Password { get; set; }
        public int Port { get; set; }
    }
}
