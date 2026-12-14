using IoTSharp.Contracts;
using Microsoft.Extensions.Configuration;
using System;
using System.IO;
using System.Text.Json;

namespace IoTSharp.Services;

/// <summary>保存平台内部 TLS 开关和域名，供服务重启后继续使用。</summary>
public sealed class SystemCertificateSettings(IConfiguration configuration)
{
    private readonly object _gate = new();
    private readonly string _directory = Path.GetFullPath(configuration["Certificate:StateDirectory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IoTSharp", "certificate"));
    private string SettingsPath => Path.Combine(_directory, "mqtt-tls.json");

    /// <summary>将已持久化的 TLS 设置应用到运行配置。</summary>
    public void Apply(MqttBrokerSetting broker)
    {
        var saved = Read();
        if (saved == null)
        {
            return;
        }

        broker.EnableTls = saved.EnableTls;
        if (!saved.UseConfiguredPaths)
        {
            ApplyPersistentPaths(broker);
        }
        if (!string.IsNullOrWhiteSpace(saved.DomainName))
        {
            broker.DomainName = saved.DomainName;
        }
    }

    /// <summary>将内部证书文件放入服务的持久化状态目录，避免发布目录切换时丢失私钥。</summary>
    public void ApplyPersistentPaths(MqttBrokerSetting broker)
    {
        broker.CACertificateFile = Path.Combine(_directory, "ca.crt");
        broker.CAPrivateKeyFile = Path.Combine(_directory, "ca.key");
        broker.Sm2CACertificateFile = Path.Combine(_directory, "sm2-ca.crt");
        broker.Sm2CAPrivateKeyFile = Path.Combine(_directory, "sm2-ca.key");
        broker.CertificateFile = Path.Combine(_directory, "server.crt");
        broker.PrivateKeyFile = Path.Combine(_directory, "server.key");
    }

    /// <summary>持久化域名和内部 TLS 开关。</summary>
    public void Save(string domainName, bool useConfiguredPaths)
    {
        lock (_gate)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(_directory);
            else
                Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var temporary = Path.Combine(_directory, $"mqtt-tls-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(new CertificateSettingsState(true, domainName, useConfiguredPaths)));
                File.Move(temporary, SettingsPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
    }

    internal CertificateSettingsState Read()
    {
        lock (_gate)
        {
            if (!File.Exists(SettingsPath))
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<CertificateSettingsState>(File.ReadAllText(SettingsPath));
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    internal sealed record CertificateSettingsState(bool EnableTls, string DomainName, bool UseConfiguredPaths = false);
}
