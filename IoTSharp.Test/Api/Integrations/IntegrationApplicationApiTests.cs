#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Controllers;
using IoTSharp.Data;
using IoTSharp.Data.Sqlite;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Services;
using IoTSharp.Services.Integrations;
using IoTSharp.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Api.Integrations;

/// <summary>通过 HTTP 验证用户管理与应用读取两个认证边界。仅替换登录用户认证，应用令牌全部走真实签发与校验。</summary>
public class IntegrationApplicationApiTests : IAsyncLifetime
{
    protected virtual bool UseSonnet => false;
    private DirectoryInfo? _directory;
    private global::SonnetDB.Data.SndbConnection? _anchor;
    private const string Manage = "/api/IntegrationApplications";
    private const string Latest = "/api/v1/integrations/devices/latest";
    private const string Query = Latest + "?pageSize=1&attributeKeys=Id,plazaId,laneNo,stationId,laneId&telemetryKeys=version,Id";
    private const string Scope = "device.latest.read";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(90));
    private CancellationToken Stop => _timeout.Token;
    private readonly Tenant _tenant = new() { Name = "测试租户" };
    private readonly Customer _customer = new() { Name = "测试客户" };
    private readonly Customer _sibling = new() { Name = "同租户其他客户" };
    private readonly Device _first = new() { Name = "车道甲" };
    private readonly Device _second = new() { Name = "车道乙" };
    private readonly Device _otherCustomerDevice = new() { Name = "其他客户车道" };
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private Operator _admin = null!, _manager = null!, _otherManager = null!, _foreign = null!, _member = null!;

    /// <summary>以独立的内存数据库和临时数据保护密钥初始化每个用例。</summary>
    public async Task InitializeAsync()
    {
        await _connection.OpenAsync(Stop);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(IntegrationApplicationApiTests).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        if (UseSonnet)
        {
            _directory = Directory.CreateTempSubdirectory("iotsharp-oauth-api-");
            var connection = $"Data Source={Path.Combine(_directory.FullName, "control")}";
            // 持有嵌入库生命周期，避免每次短请求都重新打开 WAL 和清单文件。
            _anchor = new global::SonnetDB.Data.SndbConnection(connection);
            await _anchor.OpenAsync(Stop);
            services.AddSingleton<IDataBaseModelBuilderOptions, SonnetDbModelBuilderOptions>();
            services.AddDbContext<ApplicationDbContext>(options => options.UseSonnetDB(connection));
        }
        else
        {
            services.AddSingleton<IDataBaseModelBuilderOptions, SqliteModelBuilderOptions>();
            services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connection));
        }
        services.AddIdentityCore<IdentityUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        services.AddAuthentication("TestUser").AddScheme<AuthenticationSchemeOptions, TestIdentity>("TestUser", _ => { });
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<IStorage, EFStorage>();
        services.AddSingleton(Options.Create(new AppSettings { DataBase = UseSonnet ? DataBaseType.SonnetDB : DataBaseType.Sqlite }));
        services.AddSingleton(new OnlineDemoSettings(new ConfigurationBuilder().Build()));
        services.AddMemoryCache();
        services.AddIntegrationApplications();
        services.AddControllers().AddApplicationPart(typeof(PersonalCenterController).Assembly);
        _app = builder.Build();
        _app.UseRouting();
        _app.UseRateLimiter();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync(Stop);
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("https://localhost");

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(Stop);
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in new[] { UserRole.NormalUser, UserRole.CustomerAdmin, UserRole.TenantAdmin })
            Assert.True((await roles.CreateAsync(new IdentityRole(role.ToString())).WaitAsync(Stop)).Succeeded);

        var foreign = new Customer { Name = "外部客户", Tenant = new Tenant { Name = "外部租户" } };
        _customer.Tenant = _sibling.Tenant = _tenant;
        _first.Customer = _second.Customer = _customer;
        _first.Tenant = _second.Tenant = _otherCustomerDevice.Tenant = _tenant;
        _otherCustomerDevice.Customer = _sibling;
        db.Device.AddRange(_first, _second, _otherCustomerDevice,
            new Device { Name = "已删除", Tenant = _tenant, Customer = _customer, Deleted = true },
            new Device { Name = "外部车道", Tenant = foreign.Tenant, Customer = foreign });
        db.AttributeLatest.Add(new AttributeLatest
        {
            DeviceId = _first.Id, KeyName = "Id", Type = DataType.String, Value_String = "001", DateTime = DateTime.UtcNow
        });
        db.TelemetryLatest.Add(new TelemetryLatest
        {
            DeviceId = _first.Id, KeyName = "version", Type = DataType.String, Value_String = "V1", DateTime = DateTime.UtcNow
        });
        await db.SaveChangesAsync(Stop);

        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        _admin = await SeedAsync(_customer, UserRole.TenantAdmin);
        _manager = await SeedAsync(_customer, UserRole.CustomerAdmin);
        _otherManager = await SeedAsync(_sibling, UserRole.CustomerAdmin);
        _foreign = await SeedAsync(foreign, UserRole.TenantAdmin);
        _member = await SeedAsync(_customer, UserRole.NormalUser);
        await db.SaveChangesAsync(Stop);

        _timeout.CancelAfter(TimeSpan.FromSeconds(35));
        async Task<Operator> SeedAsync(Customer owner, UserRole role)
        {
            var user = new IdentityUser(Guid.NewGuid().ToString("N"));
            Assert.True((await users.CreateAsync(user).WaitAsync(Stop)).Succeeded);
            var actor = new Operator(user.Id, owner.Tenant.Id, owner.Id, role);
            Assert.True((await users.AddClaimsAsync(user, actor.OrganizationClaims()).WaitAsync(Stop)).Succeeded);
            Assert.True((await users.AddToRolesAsync(user, actor.Roles()).WaitAsync(Stop)).Succeeded);
            db.Relationship.Add(new Relationship { Tenant = owner.Tenant, Customer = owner, IdentityUser = user });
            return actor;
        }
    }

    /// <inheritdoc />
    [Fact]
    public async Task ListMonitorUsesDedicatedKeyAndReturnsOnlyCurrentCustomerTotals()
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var settings = _app.Configuration.GetSection("ProvinceListMonitor");
        settings["TenantId"] = _tenant.Id.ToString();
        settings["CustomerId"] = _customer.Id.ToString();
        settings["Key"] = key;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var attr = await db.AttributeLatest.FirstAsync(x => x.DeviceId == _first.Id && x.KeyName == "Id", Stop);
            attr.Value_String = "6502222X01";
            db.AttributeLatest.Add(new AttributeLatest { DeviceId = _otherCustomerDevice.Id, KeyName = "Id",
                Type = DataType.String, Value_String = "6502222E02", DateTime = DateTime.UtcNow });
            db.TelemetryLatest.Add(new TelemetryLatest { DeviceId = _first.Id, KeyName = "cpuheadinfo",
                Type = DataType.String, Value_String = "2025010110", DateTime = DateTime.UtcNow });
            await db.SaveChangesAsync(Stop);
        }
        const string path = ListVersionsController.RouteName;
        var nonce = Guid.NewGuid().ToString("N");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        async Task<HttpResponseMessage> Request(string secret)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost" + path);
            request.Headers.Add("X-List-Time",ts);
            request.Headers.Add("X-List-Nonce",nonce);
            request.Headers.Add("X-List-Signature",ListVersionsController.Mac(secret,$"GET\n{path}\n{ts}\n{nonce}"));
            return await _client.SendAsync(request, Stop);
        }
        using var unauthorized = await Request("unrelated");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var res = await Request(key);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadAsStringAsync(Stop);
        Assert.Equal(ListVersionsController.Mac(key, $"OK\n{nonce}\n{body}"), res.Headers.GetValues("X-List-Signature").Single());
        Assert.DoesNotContain("6502222",body);
        var dto = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal(1,dto.GetProperty("lanes").GetInt32());
        Assert.Equal(1,dto.GetProperty("cpu").GetProperty("versions").GetProperty("2025010110").GetInt32());
        using var replay = await Request(key);
        Assert.Equal(HttpStatusCode.Unauthorized,replay.StatusCode);
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app != null)
            await _app.DisposeAsync();
        await _connection.DisposeAsync();
        if (_anchor != null)
            await _anchor.DisposeAsync();
        _timeout.Dispose();
        if (_directory is { Exists: true, LinkTarget: null } && _directory.Name.StartsWith("iotsharp-oauth-api-", StringComparison.Ordinal)
            && _directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            _directory.Delete(recursive: true);
    }

    [Fact(Timeout = 40000)]
    public async Task CustomerGrant_UsesRawPagedContract_AndRejectsAnotherApplicationsCursor()
    {
        var app = await IssueSecretAsync(_manager);
        var access = await TokenAsync(app);
        var first = await GetLatestAsync(access, Query);
        var cursor = first.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        var secondPage = Query + "&cursor=" + Uri.EscapeDataString(cursor!);
        var second = await GetLatestAsync(access, secondPage);
        Assert.Equal(JsonValueKind.Null, second.GetProperty("nextCursor").ValueKind);
        var items = new[] { Assert.Single(first.GetProperty("items").EnumerateArray()),
            Assert.Single(second.GetProperty("items").EnumerateArray()) }.ToDictionary(i => i.GetProperty("deviceId").GetGuid());
        var reported = items[_first.Id];
        Assert.Equal("001", reported.GetProperty("attributes").GetProperty("Id").GetString());
        Assert.False(reported.GetProperty("attributes").TryGetProperty("laneNo", out _));
        var version = reported.GetProperty("telemetry").GetProperty("version");
        Assert.Equal("V1", version.GetProperty("value").GetString());
        Assert.Equal(DateTimeKind.Utc, version.GetProperty("timestamp").GetDateTime().Kind);
        Assert.Empty(items[_second.Id].GetProperty("telemetry").EnumerateObject());

        var sameOwner = await TokenAsync(await IssueSecretAsync(_manager));
        using var stolen = await SendAsync(HttpMethod.Get, secondPage, bearer: sameOwner);
        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
        using var changedKeys = await SendAsync(HttpMethod.Get,
            secondPage.Replace("telemetryKeys=version,Id", "telemetryKeys=version", StringComparison.Ordinal), bearer: access);
        Assert.Equal(HttpStatusCode.BadRequest, changedKeys.StatusCode);
        using var invalidKeys = await SendAsync(HttpMethod.Get, Latest + "?telemetryKeys=private", bearer: access);
        Assert.True(invalidKeys.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden);
        using var tooLarge = await SendAsync(HttpMethod.Get, Latest + "?pageSize=201", bearer: access);
        Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
    }

    [Fact(Timeout = 40000)]
    public async Task ManagerBoundary_RejectsForeignOwnersAndStaleRoles_SeparatesLoginFromClientCredentials()
    {
        using var forgedOwner = await SendAsync(HttpMethod.Post, Manage, _manager, content: JsonContent.Create(
            new { name = "跨客户授权", tenantId = _tenant.Id, customerId = _sibling.Id, scope = "device.write" }));
        Assert.Equal(HttpStatusCode.BadRequest, forgedOwner.StatusCode);
        var managed = await IssueSecretAsync(_manager);
        foreach (var user in new[] { _admin, _otherManager, _foreign })
        {
            Stop.ThrowIfCancellationRequested();
            using var denied = await SendAsync(HttpMethod.Post, Manage + "/" + managed.Id + "/rotate", user);
            Assert.True(denied.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
            using var list = await SendAsync(HttpMethod.Get, Manage, user);
            Assert.Empty((await JsonAsync(list)).GetProperty("data").GetProperty("applications").EnumerateArray());
        }
        using var normal = await SendAsync(HttpMethod.Get, Manage, _member);
        Assert.Equal(HttpStatusCode.Forbidden, normal.StatusCode);
        using var promoted = await SendAsync(HttpMethod.Get, Manage, _member with { Role = UserRole.TenantAdmin });
        Assert.Equal(HttpStatusCode.Forbidden, promoted.StatusCode);
        using var moved = await SendAsync(HttpMethod.Get, Manage, _manager with { Customer = _sibling.Id });
        Assert.Equal(HttpStatusCode.Forbidden, moved.StatusCode);
        using var wrongScheme = await SendAsync(HttpMethod.Get, Query, _admin);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongScheme.StatusCode);
        var customerAccess = await TokenAsync(managed);
        using var appAsUser = await SendAsync(HttpMethod.Get, Manage, bearer: customerAccess);
        Assert.Equal(HttpStatusCode.Unauthorized, appAsUser.StatusCode);
        var tenantAccess = await TokenAsync(await IssueSecretAsync(_admin));
        var all = await GetLatestAsync(tenantAccess, Query.Replace("pageSize=1", "pageSize=200", StringComparison.Ordinal));
        var ids = all.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("deviceId").GetGuid()).ToArray();
        Assert.Equal(3, ids.Length);
        Assert.Contains(_otherCustomerDevice.Id, ids);
    }

    [Fact(Timeout = 40000)]
    public async Task CredentialLifecycle_RotationAndDisableInvalidateOldBearers_AndNeverExposeSecretsInAudit()
    {
        var initial = await IssueSecretAsync(_admin);
        var access = await TokenAsync(initial);
        var next = await IssueSecretAsync(_admin, initial.Id);
        Assert.True(initial.Id == next.Id && initial.Secret != next.Secret);
        await AssertRevokedAsync(initial, access);
        var renewed = await TokenAsync(next);
        await GetLatestAsync(renewed, Query);
        using var disabled = await SendAsync(HttpMethod.Post, $"{Manage}/{initial.Id}/disable", _admin);
        Assert.True((await JsonAsync(disabled)).GetProperty("data").GetBoolean());
        await AssertRevokedAsync(next, renewed);
        using var rotateDisabled = await SendAsync(HttpMethod.Post, $"{Manage}/{initial.Id}/rotate", _admin);
        Assert.False(rotateDisabled.IsSuccessStatusCode);

        using var response = await SendAsync(HttpMethod.Get, Manage, _admin);
        var data = (await JsonAsync(response)).GetProperty("data");
        var summary = Assert.Single(data.GetProperty("applications").EnumerateArray());
        Assert.False(summary.GetProperty("enabled").GetBoolean());
        Assert.Equal(Scope, summary.GetProperty("scope").GetString());
        Assert.False(summary.TryGetProperty("clientSecret", out _));
        Assert.False(summary.TryGetProperty("secretHash", out _));
        var actions = data.GetProperty("audit").EnumerateArray()
            .Where(a => a.GetProperty("actorId").GetString() == _admin.Id && a.GetProperty("clientId").GetGuid() == initial.Id)
            .Select(a => a.GetProperty("action").GetString()).ToArray();
        Assert.Contains("create", actions);
        Assert.Contains("rotate", actions);
        Assert.Contains("disable", actions);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var audit = await db.AuditLog.AsNoTracking().Take(50).ToListAsync(Stop);
        Assert.True(audit.Count >= 3);
        var serialized = JsonSerializer.Serialize(audit) + data.GetRawText();
        // 使用布尔断言，避免测试框架在失败时将凭证或完整响应打印到日志。
        foreach (var sensitive in new[] { initial.Secret, next.Secret, access, renewed, Hash(initial.Secret), Hash(next.Secret) })
            Assert.False(serialized.Contains(sensitive, StringComparison.Ordinal));

        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    [Fact(Timeout = 40000)]
    public async Task ClientCredentials_RejectsWrongScopeInsecureTransportAndDeletedCustomer()
    {
        var app = await IssueSecretAsync(_manager);
        var access = await TokenAsync(app);
        using var unsupported = await ExchangeAsync(app, grant: "password");
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal("unsupported_grant_type", (await unsupported.Content.ReadFromJsonAsync<JsonElement>(Stop)).GetProperty("error").GetString());
        using var invalid = await ExchangeAsync(app, scope: "device.write");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_scope", (await invalid.Content.ReadFromJsonAsync<JsonElement>(Stop)).GetProperty("error").GetString());
        using var insecureToken = await ExchangeAsync(app, prefix: "http://localhost");
        using var insecureRead = await SendAsync(HttpMethod.Get, "http://localhost" + Query, bearer: access);
        using var insecureManage = await SendAsync(HttpMethod.Get, "http://localhost" + Manage, _manager);
        foreach (var insecure in new[] { insecureToken, insecureRead, insecureManage })
            Assert.True(insecure.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.Customer.Where(c => c.Id == _customer.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.Deleted, true), Stop));
        await AssertRevokedAsync(app, access);
    }

    private async Task AssertRevokedAsync((Guid Id, string Secret) app, string access)
    {
        using var rejected = await ExchangeAsync(app);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("invalid_client", (await rejected.Content.ReadFromJsonAsync<JsonElement>(Stop)).GetProperty("error").GetString());
        using var read = await SendAsync(HttpMethod.Get, Query, bearer: access);
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
    }

    private async Task<(Guid Id, string Secret)> IssueSecretAsync(Operator user, Guid? rotate = null)
    {
        var path = rotate.HasValue ? $"{Manage}/{rotate}/rotate" : Manage;
        using var response = await SendAsync(HttpMethod.Post, path, user,
            content: rotate.HasValue ? null : JsonContent.Create(new { name = "LaneBoss-" + Guid.NewGuid().ToString("N") }));
        var data = (await JsonAsync(response)).GetProperty("data");
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        var secret = data.GetProperty("clientSecret").GetString();
        Assert.False(string.IsNullOrWhiteSpace(secret));
        return (data.GetProperty("clientId").GetGuid(), secret!);
    }

    private async Task<string> TokenAsync((Guid Id, string Secret) app)
    {
        using var response = await ExchangeAsync(app);
        var json = await JsonAsync(response);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        Assert.Equal("Bearer", json.GetProperty("token_type").GetString());
        Assert.InRange(json.GetProperty("expires_in").GetInt32(), 1, 3600);
        var value = json.GetProperty("access_token").GetString();
        Assert.False(string.IsNullOrWhiteSpace(value));
        return value!;
    }

    private async Task<HttpResponseMessage> ExchangeAsync((Guid Id, string Secret) app, string scope = Scope,
        string prefix = "", string grant = "client_credentials")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, prefix + "/oauth2/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = grant, ["scope"] = scope
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{app.Id:D}:{app.Secret}")));
        return await _client.SendAsync(request, Stop);
    }

    private async Task<JsonElement> GetLatestAsync(string access, string path)
    {
        using var response = await SendAsync(HttpMethod.Get, path, bearer: access);
        var json = await JsonAsync(response);
        Assert.False(json.TryGetProperty("data", out _));
        return json;
    }

    private async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Stop);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Operator? user = null,
        string? bearer = null, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (user != null)
        {
            request.Headers.Add("X-Test-User", user.Id);
            request.Headers.Add("X-Test-Tenant", user.Tenant.ToString());
            request.Headers.Add("X-Test-Customer", user.Customer.ToString());
            request.Headers.Add("X-Test-Role", user.Role.ToString());
        }
        if (bearer != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return await _client.SendAsync(request, Stop);
    }

    private sealed record Operator(string Id, Guid Tenant, Guid Customer, UserRole Role)
    {
        internal Claim[] OrganizationClaims() =>
            [new(IoTSharpClaimTypes.Tenant, Tenant.ToString()), new(IoTSharpClaimTypes.Customer, Customer.ToString())];

        internal string[] Roles() => Role switch
        {
            UserRole.TenantAdmin => [nameof(UserRole.NormalUser), nameof(UserRole.CustomerAdmin), nameof(UserRole.TenantAdmin)],
            UserRole.CustomerAdmin => [nameof(UserRole.NormalUser), nameof(UserRole.CustomerAdmin)],
            _ => [nameof(UserRole.NormalUser)]
        };
    }

    private sealed class TestIdentity(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var id))
                return Task.FromResult(AuthenticateResult.NoResult());
            var actor = new Operator(id.ToString(), Guid.Parse(Request.Headers["X-Test-Tenant"].ToString()),
                Guid.Parse(Request.Headers["X-Test-Customer"].ToString()),
                Enum.Parse<UserRole>(Request.Headers["X-Test-Role"].ToString()));
            var identity = new ClaimsIdentity(Scheme.Name);
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, actor.Id));
            identity.AddClaims(actor.OrganizationClaims());
            identity.AddClaims(actor.Roles().Select(role => new Claim(ClaimTypes.Role, role)));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}

/// <summary>使用现有发布包验证应用签发、游标查询和撤销在 SonnetDB 上的实际翻译与执行。</summary>
public sealed class SonnetIntegrationApplicationApiTests : IntegrationApplicationApiTests
{
    protected override bool UseSonnet => true;
}
