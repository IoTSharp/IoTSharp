#nullable enable

using System;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>通过真实 HTTP、JWT 和本地 SQLite 验证 GraphQL 管理查询。</summary>
public sealed class GraphQlHttpIntegrationTests(GraphQlHttpIntegrationTests.LocalHost fixture)
    : IClassFixture<GraphQlHttpIntegrationTests.LocalHost>
{
    /// <summary>验证身份、角色及租户和客户声明在执行查询前生效。</summary>
    [Fact(Timeout = 30000)]
    public async Task Post_RequiresNormalUserAndValidScope()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var client = fixture.App.CreateClient();
        var payload = new { query = "{ products { totalCount } }" };

        using var anonymous = await client.PostAsJsonAsync("/graphql", payload, token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        Authorize(client, Guid.NewGuid(), Guid.NewGuid(), UserRole.SystemAdmin);
        using var wrongRole = await client.PostAsJsonAsync("/graphql", payload, token);
        Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);

        Authorize(client, Guid.NewGuid(), Guid.Empty, UserRole.NormalUser);
        using var invalidScope = await client.PostAsJsonAsync("/graphql", payload, token);
        Assert.Equal(HttpStatusCode.Forbidden, invalidScope.StatusCode);
    }

    /// <summary>验证组合查询、租户隔离、分页及设备状态、最新属性与告警的读取。</summary>
    [Fact(Timeout = 30000)]
    public async Task Post_ComposesFiveDomainsAndScopesDeviceData()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var seeded = await SeedWorkspaceAsync(token);
        using var client = fixture.App.CreateClient();
        Authorize(client, seeded.TenantId, seeded.CustomerId, UserRole.NormalUser);

        using var document = await QueryAsync(client, """
            query Workspace($keys: [String!]!, $product: ID!, $asset: ID!) {
              products(first: 1) { totalCount items { id } }
              assets(first: 1) { totalCount items { id } }
              edgeNodes(first: 1) { totalCount items { id gatewayId } }
              releasePlans(first: 1) { totalCount items { id } }
              devices(first: 1, name: "Line", onlyActive: true, onlyConnected: true) {
                totalCount
                items {
                  id
                  name
                  productId
                  gatewayId
                  active
                  connected
                  activeObservedAtDateTime
                  connectedObservedAtDateTime
                  latestAttributes(keys: $keys) { key value }
                  alarmSummary { activeCount unacknowledgedCount }
                }
              }
              secondPage: devices(first: 1, offset: 1, name: "Line") {
                totalCount
                items { id }
              }
              related: devices(first: 1, productId: $product, assetId: $asset) {
                totalCount
                items { id }
              }
            }
            """, new { keys = new[] { "lineLabel", "devicePassword", "connection" }, product = seeded.ProductId, asset = seeded.AssetId },
            token);

        var data = document.RootElement.GetProperty("data");
        AssertPageItem(data, "products", 1, seeded.ProductId);
        AssertPageItem(data, "assets", 1, seeded.AssetId);
        var edgeNode = AssertPageItem(data, "edgeNodes", 1, seeded.EdgeNodeId);
        AssertPageItem(data, "releasePlans", 1, seeded.ReleasePlanId);
        AssertPageItem(data, "secondPage", 2, seeded.OfflineDeviceId);
        AssertPageItem(data, "related", 1, seeded.OnlineDeviceId);

        var device = AssertPageItem(data, "devices", 1, seeded.OnlineDeviceId);
        Assert.Equal("Line A", device.GetProperty("name").GetString());
        Assert.Equal(seeded.ProductId, Guid.Parse(device.GetProperty("productId").GetString()!));
        Assert.Equal(edgeNode.GetProperty("gatewayId").GetString(), device.GetProperty("gatewayId").GetString());
        Assert.True(device.GetProperty("active").GetBoolean());
        Assert.True(device.GetProperty("connected").GetBoolean());
        Assert.True(device.GetProperty("activeObservedAtDateTime").ValueKind == JsonValueKind.String);
        Assert.True(device.GetProperty("connectedObservedAtDateTime").ValueKind == JsonValueKind.String);
        Assert.Equal(2, device.GetProperty("alarmSummary").GetProperty("activeCount").GetInt32());
        Assert.Equal(1, device.GetProperty("alarmSummary").GetProperty("unacknowledgedCount").GetInt32());
        var attributes = device.GetProperty("latestAttributes").EnumerateArray().ToArray();
        var attribute = Assert.Single(attributes, item => item.GetProperty("key").GetString() == "lineLabel");
        Assert.Equal("Packing", attribute.GetProperty("value").GetString());
        var connection = Assert.Single(attributes, item => item.GetProperty("key").GetString() == "connection");
        var connectionValue = connection.GetProperty("value").GetString();
        Assert.Contains("broker", connectionValue, StringComparison.Ordinal);
        Assert.DoesNotContain("nested-secret", connectionValue, StringComparison.Ordinal);
        Assert.DoesNotContain("password", connectionValue, StringComparison.OrdinalIgnoreCase);
    }

    private void Authorize(HttpClient client, Guid tenantId, Guid customerId, UserRole role)
    {
        var configuration = fixture.App.Services.GetRequiredService<IConfiguration>();
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuration["JwtKey"]!));
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = configuration["JwtIssuer"],
            Audience = configuration["JwtAudience"],
            Subject = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim(ClaimTypes.Role, role.ToString()),
                new Claim(IoTSharpClaimTypes.Tenant, tenantId.ToString()),
                new Claim(IoTSharpClaimTypes.Customer, customerId.ToString())
            ]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", handler.WriteToken(token));
    }

    private static async Task<JsonDocument> QueryAsync(
        HttpClient client, string query, object variables, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync("/graphql", new { query, variables }, token);
        var body = await response.Content.ReadAsStringAsync(token);
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");

        var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("errors", out var errors))
        {
            var details = errors.GetRawText();
            document.Dispose();
            Assert.Fail(details);
        }

        return document;
    }

    private static JsonElement AssertPageItem(JsonElement data, string name, int totalCount, Guid id)
    {
        var page = data.GetProperty(name);
        Assert.Equal(totalCount, page.GetProperty("totalCount").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(id, Guid.Parse(item.GetProperty("id").GetString()!));
        return item;
    }

    private async Task<Workspace> SeedWorkspaceAsync(CancellationToken token)
    {
        using var scope = fixture.App.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = new Tenant { Name = "GraphQL tenant" };
        var otherTenant = new Tenant { Name = "Other tenant" };
        var customer = new Customer { Tenant = tenant, Name = "GraphQL customer" };
        var siblingCustomer = new Customer { Tenant = tenant, Name = "Sibling customer" };
        var foreignCustomer = new Customer { Tenant = otherTenant, Name = "Foreign customer" };
        var managed = AddWorkspace(customer);
        AddWorkspace(siblingCustomer);
        AddWorkspace(foreignCustomer);

        var offline = new Device
        {
            Name = "Line B", Tenant = tenant, Customer = customer,
            TenantId = tenant.Id, CustomerId = customer.Id
        };
        var deletedAsset = new Asset
        {
            Name = "Deleted asset", Tenant = tenant, Customer = customer, Deleted = true
        };
        context.AddRange(offline, deletedAsset);
        context.AttributeLatest.AddRange(
            new AttributeLatest
            {
                Catalog = DataCatalog.AttributeLatest, DeviceId = managed.OnlineDeviceId,
                KeyName = Constants._Active, Type = DataType.Boolean,
                DataSide = DataSide.ServerSide, DateTime = DateTime.UtcNow, Value_Boolean = true
            },
            new AttributeLatest
            {
                Catalog = DataCatalog.AttributeLatest, DeviceId = managed.OnlineDeviceId,
                KeyName = Constants._Connected, Type = DataType.Boolean,
                DataSide = DataSide.ServerSide, DateTime = DateTime.UtcNow, Value_Boolean = true
            },
            Attribute(managed.OnlineDeviceId, "lineLabel", "Packing"),
            Attribute(managed.OnlineDeviceId, "devicePassword", "sensitive-test-value"),
            Attribute(managed.OnlineDeviceId, "connection", "{\"label\":\"broker\",\"password\":\"nested-secret\"}"),
            Attribute(managed.OnlineDeviceId, "unrequested", "unrequested-value"));
        context.Alarms.AddRange(
            Alarm(managed.OnlineDeviceId, customer, AlarmStatus.Active_UnAck),
            Alarm(managed.OnlineDeviceId, customer, AlarmStatus.Active_Ack),
            Alarm(managed.OnlineDeviceId, customer, AlarmStatus.Cleared_Act),
            Alarm(managed.OnlineDeviceId, siblingCustomer, AlarmStatus.Active_UnAck));
        await context.SaveChangesAsync(token);
        return managed with { OfflineDeviceId = offline.Id };

        Workspace AddWorkspace(Customer owner)
        {
            var product = new Product { Name = "GraphQL product", Tenant = owner.Tenant, Customer = owner };
            var asset = new Asset { Name = "GraphQL asset", Tenant = owner.Tenant, Customer = owner };
            var gateway = new Gateway
            {
                Name = "Gateway", DeviceType = DeviceType.Gateway, Tenant = owner.Tenant, Customer = owner,
                TenantId = owner.Tenant.Id, CustomerId = owner.Id
            };
            var device = new Device
            {
                Name = "Line A", Tenant = owner.Tenant, Customer = owner, Product = product, Owner = gateway,
                TenantId = owner.Tenant.Id, CustomerId = owner.Id
            };
            asset.OwnedAssets.Add(new AssetRelation { Name = "Line label", DeviceId = device.Id, KeyName = "lineLabel" });
            var edgeNode = new EdgeNode
            {
                Name = "GraphQL edge", Gateway = gateway, GatewayId = gateway.Id,
                Tenant = owner.Tenant, Customer = owner, TenantId = owner.Tenant.Id, CustomerId = owner.Id
            };
            var releasePlan = new ReleasePlan
            {
                Name = "GraphQL release", Tenant = owner.Tenant, Customer = owner,
                TenantId = owner.Tenant.Id, CustomerId = owner.Id
            };
            context.AddRange(product, asset, gateway, device, edgeNode, releasePlan);
            return new Workspace(owner.Tenant.Id, owner.Id, product.Id, asset.Id, edgeNode.Id, releasePlan.Id, device.Id, Guid.Empty);
        }
    }

    private static AttributeLatest Attribute(Guid deviceId, string key, string value) => new()
    {
        Catalog = DataCatalog.AttributeLatest,
        DeviceId = deviceId,
        KeyName = key,
        Type = DataType.String,
        DataSide = DataSide.ServerSide,
        DateTime = DateTime.UtcNow,
        Value_String = value
    };

    private static Alarm Alarm(Guid deviceId, Customer customer, AlarmStatus status) => new()
    {
        OriginatorId = deviceId,
        OriginatorType = OriginatorType.Device,
        Tenant = customer.Tenant,
        Customer = customer,
        AlarmStatus = status,
        AlarmType = "GraphQL audit"
    };

    private sealed record Workspace(
        Guid TenantId, Guid CustomerId, Guid ProductId, Guid AssetId, Guid EdgeNodeId,
        Guid ReleasePlanId, Guid OnlineDeviceId, Guid OfflineDeviceId);

    /// <summary>复用应用集成测试宿主并使用无需 Docker 的本地存储配置。</summary>
    public sealed class LocalHost : IAsyncLifetime
    {
        public AppFixture App { get; } = new();

        public Task InitializeAsync()
        {
            var directory = App.CreateDataDirectory();
            var connection = $"Data Source={Path.Combine(directory, "IoTSharp.db")}";
            return App.InitializeProfileAsync(new IoTSharpTestProfile
            {
                Name = "graphql-sqlite",
                DataBase = DataBaseType.Sqlite,
                TelemetryStorage = TelemetryStorage.SingleTable,
                MainConnectionString = connection,
                TelemetryConnectionString = connection,
                BlobStorageConnectionString = $"disk://path={Path.Combine(directory, "BlobStorage")}",
                MqttBrokerPort = 0,
                CoapPort = 0
            });
        }

        public Task DisposeAsync() => App.DisposeAsync();
    }
}
