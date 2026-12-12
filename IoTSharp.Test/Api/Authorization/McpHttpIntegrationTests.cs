#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>验证 MCP Streamable HTTP 工具注册、分页和租户隔离。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class McpHttpIntegrationTests(AppFixture fixture)
{
    private const string ProtocolVersion = "2025-03-26";
    private const string DuplicateName = "mcp-http-same-name";
    private const string ReadingAttribute = "site";

    [Fact(Timeout = 60000)]
    public async Task StreamableHttp_ListsToolsPagesDevicesAndEnforcesScope()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var cancellation = timeout.Token;
        var tenantAKey = Guid.NewGuid().ToString("N");
        var tenantBKey = Guid.NewGuid().ToString("N");
        var tenantA = CreateTenant(tenantAKey);
        var tenantB = CreateTenant(tenantBKey);
        var firstDevice = new Device { Name = DuplicateName, Tenant = tenantA };
        var secondDevice = new Device { Name = DuplicateName, Tenant = tenantA };
        var otherTenantDevice = new Device { Name = DuplicateName, Tenant = tenantB };

        using (var scope = fixture.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            context.AddRange(firstDevice, secondDevice, otherTenantDevice,
                Reading(firstDevice, "site-a"), Reading(secondDevice, "site-b"), Reading(otherTenantDevice, "site-c"),
                SensitiveConnection(firstDevice),
                new AttributeLatest
                {
                    DeviceId = firstDevice.Id,
                    Catalog = DataCatalog.AttributeLatest,
                    KeyName = Constants._Active,
                    DateTime = DateTime.UtcNow,
                    Type = DataType.Boolean,
                    Value_Boolean = true
                });
            await context.SaveChangesAsync(cancellation);
        }

        using var client = fixture.CreateClient();
        var tenantAEndpoint = new Uri(client.BaseAddress!, $"mcp/{tenantAKey}");
        var tenantBEndpoint = new Uri(client.BaseAddress!, $"mcp/{tenantBKey}");

        var initialized = await SendAsync(tenantAEndpoint, "initialize", new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "iotsharp-test", version = "1.0" }
        });
        Assert.Equal(ProtocolVersion, initialized.GetProperty("protocolVersion").GetString());
        Assert.False(initialized.GetRawText().Contains(tenantAKey, StringComparison.Ordinal), "MCP initialization exposed the credential.");
        Assert.False(initialized.GetProperty("capabilities").TryGetProperty("experimental", out _));
        await SendAsync(tenantAEndpoint, "notifications/initialized", new { }, notification: true);

        var tools = (await SendAsync(tenantAEndpoint, "tools/list", new { }))
            .GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
        Assert.Contains("DevicesListPaged", tools);
        Assert.Contains("get_device_status_by_id", tools);
        Assert.Contains("get_device_attributes_by_id", tools);
        Assert.Contains("get_device_attribute_by_id", tools);
        Assert.Contains("get_device_attributes", tools);

        var pageZero = await CallAsync(tenantAEndpoint, "DevicesListPaged", new { offset = 0, limit = 1 });
        var pageOne = await CallAsync(tenantAEndpoint, "DevicesListPaged", new { offset = 1, limit = 1 });
        var pageTwo = await CallAsync(tenantAEndpoint, "DevicesListPaged", new { offset = 2, limit = 1 });
        var pageIds = new[] { ReadOnlyDeviceId(pageZero), ReadOnlyDeviceId(pageOne) };
        Assert.Equal(new[] { firstDevice.Id, secondDevice.Id }.Order(), pageIds);
        Assert.Empty(ReadJson(pageTwo).EnumerateArray());

        var ambiguous = await CallAsync(tenantAEndpoint, "get_device_attributes", new { deviceName = DuplicateName });
        Assert.Empty(ReadJson(ambiguous).EnumerateObject());
        var noName = await CallAsync(tenantAEndpoint, "get_device_attributes", new { deviceName = "mcp-http-missing" });
        Assert.Empty(ReadJson(noName).EnumerateObject());

        var firstStatus = await CallAsync(tenantAEndpoint, "get_device_status_by_id", new { deviceId = firstDevice.Id });
        Assert.True(ReadJson(firstStatus).GetBoolean());
        var firstAttributes = await CallAsync(tenantAEndpoint, "get_device_attributes_by_id", new { deviceId = firstDevice.Id });
        Assert.Equal("site-a", ReadJson(firstAttributes).GetProperty(ReadingAttribute).GetString());
        var firstAttributeJson = ReadJson(firstAttributes).GetRawText();
        Assert.DoesNotContain("secret-value", firstAttributeJson, StringComparison.Ordinal);
        Assert.DoesNotContain("operator", firstAttributeJson, StringComparison.Ordinal);
        Assert.Contains("broker.example", firstAttributeJson, StringComparison.Ordinal);
        var secondAttribute = await CallAsync(tenantAEndpoint, "get_device_attribute_by_id",
            new { deviceId = secondDevice.Id, attributeName = ReadingAttribute });
        Assert.Equal("site-b", ReadText(secondAttribute));

        var foreignAttributes = await CallAsync(tenantAEndpoint, "get_device_attributes_by_id", new { deviceId = otherTenantDevice.Id });
        Assert.Empty(ReadJson(foreignAttributes).EnumerateObject());
        var absentAttributes = await CallAsync(tenantAEndpoint, "get_device_attributes_by_id", new { deviceId = Guid.Empty });
        Assert.Empty(ReadJson(absentAttributes).EnumerateObject());
        var foreignStatus = await CallResultAsync(tenantAEndpoint, "get_device_status_by_id", new { deviceId = otherTenantDevice.Id });
        Assert.Empty(foreignStatus.GetProperty("content").EnumerateArray());

        var otherTenantAttributes = await CallAsync(tenantBEndpoint, "get_device_attributes_by_id", new { deviceId = otherTenantDevice.Id });
        Assert.Equal("site-c", ReadJson(otherTenantAttributes).GetProperty(ReadingAttribute).GetString());
        var blockedOwnStatus = await CallResultAsync(tenantBEndpoint, "get_device_status_by_id", new { deviceId = firstDevice.Id });
        Assert.Empty(blockedOwnStatus.GetProperty("content").EnumerateArray());

        async Task<JsonElement> CallResultAsync(Uri endpoint, string name, object arguments)
        {
            var result = await SendAsync(endpoint, "tools/call", new { name, arguments });
            Assert.False(result.TryGetProperty("isError", out var error) && error.GetBoolean(), $"MCP {name} failed.");
            return result;
        }

        async Task<JsonElement> CallAsync(Uri endpoint, string name, object arguments)
        {
            return (await CallResultAsync(endpoint, name, arguments)).GetProperty("content");
        }

        async Task<JsonElement> SendAsync(Uri endpoint, string method, object parameters, bool notification = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);
            request.Content = notification
                ? JsonContent.Create(new { jsonrpc = "2.0", method, @params = parameters })
                : JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = parameters });
            using var response = await client.SendAsync(request, cancellation);
            Assert.Equal(notification ? HttpStatusCode.Accepted : HttpStatusCode.OK, response.StatusCode);
            if (notification)
            {
                return default;
            }

            var body = await response.Content.ReadAsStringAsync(cancellation);
            var json = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
                ? body.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))["data:".Length..].Trim()
                : body;
            using var message = JsonDocument.Parse(json);
            Assert.Equal("2.0", message.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal(1, message.RootElement.GetProperty("id").GetInt32());
            Assert.False(message.RootElement.TryGetProperty("error", out _), $"MCP {method} returned a JSON-RPC error.");
            return message.RootElement.GetProperty("result").Clone();
        }
    }

    private static Tenant CreateTenant(string apiKey)
    {
        var label = $"mcp-http-{Guid.NewGuid():N}";
        return new Tenant
        {
            Name = label,
            Email = $"{label}@example.test",
            AISettings = new AISettings { Name = label, MCP_API_KEY = apiKey, Enable = true, Role = UserRole.TenantAdmin }
        };
    }

    private static AttributeLatest Reading(Device device, string value) => new()
    {
        DeviceId = device.Id,
        Catalog = DataCatalog.AttributeLatest,
        KeyName = ReadingAttribute,
        DateTime = DateTime.UtcNow,
        Type = DataType.String,
        Value_String = value
    };

    private static AttributeLatest SensitiveConnection(Device device) => new()
    {
        DeviceId = device.Id,
        Catalog = DataCatalog.AttributeLatest,
        KeyName = "connection",
        DateTime = DateTime.UtcNow,
        Type = DataType.Json,
        Value_Json = "{\"host\":\"broker.example\",\"username\":\"operator\",\"password\":\"secret-value\"}"
    };

    private static Guid ReadOnlyDeviceId(JsonElement content)
        => Assert.Single(ReadJson(content).EnumerateArray()).GetProperty("id").GetGuid();

    private static JsonElement ReadJson(JsonElement content)
        => JsonSerializer.Deserialize<JsonElement>(ReadText(content));

    private static string ReadText(JsonElement content)
        => Assert.Single(content.EnumerateArray()).GetProperty("text").GetString()!;
}
