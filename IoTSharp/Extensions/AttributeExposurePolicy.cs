using System;
using System.Collections.Generic;
using System.Linq;

namespace IoTSharp.Extensions;

/// <summary>统一判断设备属性是否可能包含连接凭据或密钥。</summary>
public static class AttributeExposurePolicy
{
    private static readonly string[] SensitiveFragments =
    [
        "password",
        "passwd",
        "secret",
        "token",
        "apikey",
        "accesskey",
        "privatekey",
        "credential",
        "certificate",
        "certpem",
        "connectionstring"
    ];

    /// <summary>判断属性键是否属于默认敏感键集合。</summary>
    /// <param name="keyName">属性键名。</param>
    /// <returns>键名包含凭据、密钥或令牌语义时返回 true。</returns>
    public static bool IsSensitiveKey(string keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        var normalized = new string(keyName
            .Where(char.IsLetterOrDigit)
            .ToArray())
            .ToLowerInvariant();

        return SensitiveFragments.Any(normalized.Contains);
    }

    /// <summary>判断指定读取通道是否可以包含敏感属性值。</summary>
    /// <param name="keyName">属性键名。</param>
    /// <param name="includeSensitiveValues">是否为受控管理端读取。</param>
    /// <returns>允许返回值时为 true。</returns>
    public static bool CanExposeValue(string keyName, bool includeSensitiveValues)
        => includeSensitiveValues || !IsSensitiveKey(keyName);

    /// <summary>返回过滤敏感属性后的键值集合。</summary>
    /// <param name="values">原始属性键值。</param>
    /// <returns>不包含敏感键的副本。</returns>
    public static Dictionary<string, object> FilterValues(
        IEnumerable<KeyValuePair<string, object>> values)
        => values
            .Where(item => !IsSensitiveKey(item.Key))
            .ToDictionary(item => item.Key, item => item.Value);
}
