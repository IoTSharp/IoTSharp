using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace IoTSharp.Extensions;

/// <summary>统一判断设备属性是否可能包含连接凭据或密钥。</summary>
public static class AttributeExposurePolicy
{
    private static readonly string[] SensitiveFragments =
    [
        "password",
        "passwd",
        "pwd",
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

    private static readonly string[] SensitiveNames =
    [
        "username",
        "login",
        "pwd",
        "auth",
        "authorization"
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

        return SensitiveNames.Contains(normalized, StringComparer.Ordinal)
            || SensitiveFragments.Any(normalized.Contains);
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
            .Where(item => CanExposeValue(item.Key, includeSensitiveValues: false))
            .ToDictionary(item => item.Key, item => FilterValue(item.Key, item.Value));

    /// <summary>过滤属性值中的嵌套 JSON 凭据。</summary>
    /// <param name="keyName">属性键名。</param>
    /// <param name="value">属性值。</param>
    /// <returns>经过默认凭据策略过滤后的值。</returns>
    public static object FilterValue(string keyName, object value)
    {
        if (!CanExposeValue(keyName, includeSensitiveValues: false) || value is null)
        {
            return null;
        }

        if (value is JsonElement jsonElement)
        {
            return FilterJsonElement(jsonElement);
        }

        if (value is not string text)
        {
            return value;
        }

        if (LooksLikeJson(text))
        {
            try
            {
                var node = JsonNode.Parse(text);
                return node is null ? value : FilterJsonNode(node).ToJsonString();
            }
            catch (JsonException)
            {
                return value;
            }
        }

        if (LooksLikeXml(text))
        {
            try
            {
                var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
                if (document.Root is null || IsSensitiveKey(document.Root.Name.LocalName))
                {
                    return null;
                }

                FilterXmlElement(document.Root);
                return document.ToString(SaveOptions.DisableFormatting);
            }
            catch (System.Xml.XmlException)
            {
                return value;
            }
        }

        return value;
    }

    private static object FilterJsonElement(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(value.GetRawText());
            if (node is null)
            {
                return value;
            }

            var filtered = FilterJsonNode(node).ToJsonString();
            using var document = JsonDocument.Parse(filtered);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return value;
        }
    }

    private static bool LooksLikeJson(string value)
    {
        var text = value.Trim();
        return text.Length >= 2
            && ((text[0] == '{' && text[^1] == '}') || (text[0] == '[' && text[^1] == ']'));
    }

    private static bool LooksLikeXml(string value)
    {
        var text = value.TrimStart();
        return text.StartsWith("<", StringComparison.Ordinal) && text.EndsWith(">", StringComparison.Ordinal);
    }

    private static JsonNode FilterJsonNode(JsonNode node)
    {
        if (node is JsonObject jsonObject)
        {
            foreach (var property in jsonObject.ToList())
            {
                if (IsSensitiveKey(property.Key))
                {
                    jsonObject.Remove(property.Key);
                    continue;
                }

                if (property.Value is not null)
                {
                    FilterJsonNode(property.Value);
                }
            }
        }
        else if (node is JsonArray jsonArray)
        {
            foreach (var item in jsonArray)
            {
                if (item is not null)
                {
                    FilterJsonNode(item);
                }
            }
        }

        return node;
    }

    private static void FilterXmlElement(XElement element)
    {
        foreach (var attribute in element.Attributes().ToList())
        {
            if (IsSensitiveKey(attribute.Name.LocalName))
            {
                attribute.Remove();
            }
        }

        foreach (var child in element.Elements().ToList())
        {
            if (IsSensitiveKey(child.Name.LocalName))
            {
                child.Remove();
                continue;
            }

            FilterXmlElement(child);
        }
    }
}
