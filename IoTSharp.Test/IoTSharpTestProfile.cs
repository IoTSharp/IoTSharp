#nullable enable

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using IoTSharp.Contracts;

namespace IoTSharp.Test;

/// <summary>集中验证 IoTSharpTestProfile 相关的测试行为。</summary>
public sealed class IoTSharpTestProfile
{
    private static readonly string TestJwtKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public required string Name { get; init; }

    public required DataBaseType DataBase { get; init; }

    public required TelemetryStorage TelemetryStorage { get; init; }

    public EventBusFramework EventBus { get; init; } = EventBusFramework.CAP;

    public EventBusStore EventBusStore { get; init; } = EventBusStore.InMemory;

    public EventBusMQ EventBusMQ { get; init; } = EventBusMQ.InMemory;

    public CachingUseIn CachingUseIn { get; init; } = CachingUseIn.InMemory;
    public bool PersistQuartzJobs { get; init; }
    public int MqttBrokerPort { get; init; } = 1883;
    public MqttBrokerSetting? MqttTls { get; init; }
    public string? CertificateStateDirectory { get; init; }
    public int CoapPort { get; init; } = 5683;

    public string? MainConnectionString { get; init; }

    public string? TelemetryConnectionString { get; init; }

    public string? EventBusStoreConnectionString { get; init; }

    public string? EventBusMqConnectionString { get; init; }

    public string? BlobStorageConnectionString { get; init; }

    public string? CachingUseRedisHosts { get; init; }

    public string? CachingUseSonnetDBConnectionString { get; init; }

    public string CachingUseSonnetDBKeyspace { get; init; } = "cache";

    public string CachingUseSonnetDBNamespace { get; init; } = "iotsharp-test";

    public int ConsumerThreadCount { get; init; } = 2;

    public int DbContextPoolSize { get; init; } = 32;

    public bool SupportsExternalEventBus => EventBusStore != EventBusStore.InMemory || EventBusMQ != EventBusMQ.InMemory;

    /// <summary>封装 ToHostSettings 使用的测试辅助逻辑。</summary>
    public IReadOnlyDictionary<string, string> ToHostSettings()
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DataBase"] = Enum.GetName(DataBase)!,
            ["TelemetryStorage"] = Enum.GetName(TelemetryStorage)!,
            ["EventBus"] = Enum.GetName(EventBus)!,
            ["EventBusStore"] = Enum.GetName(EventBusStore)!,
            ["EventBusMQ"] = Enum.GetName(EventBusMQ)!,
            ["CachingUseIn"] = Enum.GetName(CachingUseIn)!,
            ["Quartz:UseSonnetDB"] = PersistQuartzJobs.ToString(),
            ["MqttBroker:Port"] = MqttBrokerPort.ToString(),
            ["CoapServer:Port"] = CoapPort.ToString(),
            ["CoapServer:DefaultPort"] = CoapPort.ToString(),
            ["ConsumerThreadCount"] = ConsumerThreadCount.ToString(),
            ["DbContextPoolSize"] = DbContextPoolSize.ToString(),
            ["JwtKey"] = TestJwtKey,
            ["JwtExpireHours"] = "24",
            ["JwtIssuer"] = "IoTSharp.Net",
            ["JwtAudience"] = "IoTSharp.Net",
            ["ConnectionStrings:IoTSharp"] = Required(MainConnectionString, nameof(MainConnectionString)),
            ["ConnectionStrings:TelemetryStorage"] = Required(TelemetryConnectionString, nameof(TelemetryConnectionString)),
            ["ConnectionStrings:EventBusStore"] = EventBusStoreConnectionString ?? string.Empty,
            ["ConnectionStrings:EventBusMQ"] = EventBusMqConnectionString ?? string.Empty,
            ["ConnectionStrings:BlobStorage"] = BlobStorageConnectionString ?? string.Empty
        };

        if (MqttTls is { } tls)
        {
            settings["MqttBroker:BindAddress"] = tls.BindAddress;
            settings["MqttBroker:EnableTls"] = tls.EnableTls.ToString();
            settings["MqttBroker:TlsPort"] = tls.TlsPort.ToString();
            settings["MqttBroker:DomainName"] = tls.DomainName;
            settings["MqttBroker:CACertificateFile"] = tls.CACertificateFile;
            settings["MqttBroker:CAPrivateKeyFile"] = tls.CAPrivateKeyFile;
            settings["MqttBroker:CertificateFile"] = tls.CertificateFile;
            settings["MqttBroker:PrivateKeyFile"] = tls.PrivateKeyFile;
            settings["MqttBroker:EnableSm2Certificates"] = tls.EnableSm2Certificates.ToString();
            settings["MqttBroker:Sm2CACertificateFile"] = tls.Sm2CACertificateFile;
            settings["MqttBroker:Sm2CAPrivateKeyFile"] = tls.Sm2CAPrivateKeyFile;
        }

        if (CertificateStateDirectory is { } certificateDirectory)
            settings["Certificate:StateDirectory"] = certificateDirectory;

        // 根据当前测试条件选择对应的验证路径。
        if (!string.IsNullOrWhiteSpace(CachingUseRedisHosts))
        {
            settings["CachingUseRedisHosts"] = CachingUseRedisHosts!;
        }

        // 根据当前测试条件选择对应的验证路径。
        if (!string.IsNullOrWhiteSpace(CachingUseSonnetDBConnectionString))
        {
            settings["CachingUseSonnetDBConnectionString"] = CachingUseSonnetDBConnectionString!;
            settings["CachingUseSonnetDBKeyspace"] = CachingUseSonnetDBKeyspace;
            settings["CachingUseSonnetDBNamespace"] = CachingUseSonnetDBNamespace;
        }

        return settings;
    }

    /// <summary>验证 Required 对应的测试场景。</summary>
    private static string Required(string? value, string name)
    {
        // 根据当前测试条件选择对应的验证路径。
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{name} is required for an IoTSharp test profile.");
        }

        return value;
    }
}
