#nullable enable
using System;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using IoTSharp.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IoTSharp.Services.Integrations;

/// <summary>令牌与游标分别使用独立的保护用途。保护内容不含密钥、用户角色或用户登录标识。</summary>
public sealed class IntegrationTokens(IDataProtectionProvider provider)
{
    internal const string Scheme = "IntegrationBearer";
    internal const string TokenLimit = "IntegrationToken";
    internal const int LifetimeSeconds = 300;
    internal sealed record Grant(Guid ClientId, Guid Version, Guid TenantId, Guid? CustomerId, string Scope);
    internal sealed record Cursor(Grant Owner, Guid LastId, string Keys);
    private readonly ITimeLimitedDataProtector _tokens = provider.CreateProtector("IoTSharp.Integration.Access.v1").ToTimeLimitedDataProtector();
    private readonly ITimeLimitedDataProtector _cursors = provider.CreateProtector("IoTSharp.Integration.Cursor.v1").ToTimeLimitedDataProtector();

    internal static Grant For(IntegrationApplication app)
        => new(app.Id, app.CredentialVersion, app.TenantId, app.CustomerId, app.Scope);

    internal string Issue(IntegrationApplication app) =>
        _tokens.Protect(JsonSerializer.Serialize(For(app)), TimeSpan.FromSeconds(LifetimeSeconds));

    internal string Next(IntegrationApplication app, Guid lastId, string keys) =>
        _cursors.Protect(JsonSerializer.Serialize(new Cursor(For(app), lastId, keys)), TimeSpan.FromMinutes(15));

    internal Grant? ReadToken(string value) => Decode<Grant>(_tokens, value);
    internal Cursor? ReadCursor(string value) => Decode<Cursor>(_cursors, value);

    private static T? Decode<T>(ITimeLimitedDataProtector protector, string value) where T : class
    {
        if (value.Length is < 1 or > 2048)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(protector.Unprotect(value));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}

/// <summary>只有明确选择第三方方案的接口才会接受此令牌。逐次读取凭据版本使禁用与轮换立即生效。</summary>
internal sealed class IntegrationAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder, IntegrationTokens tokens, ApplicationDbContext db,
    IntegrationApplicationService applications)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization;
        if (!Request.IsHttps || header.Count != 1 || !AuthenticationHeaderValue.TryParse(header[0], out var auth)
            || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || auth.Parameter == null
            || tokens.ReadToken(auth.Parameter) is not { Scope: IntegrationApplicationService.Scope } grant)
            return AuthenticateResult.Fail("invalid_token");

        var token = Context.RequestAborted;
        var app = await db.IntegrationApplications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == grant.ClientId, token);
        if (app == null || app.DisabledAtUtc.HasValue || IntegrationTokens.For(app) != grant
            || !await applications.ActiveAsync(app.TenantId, app.CustomerId, token))
            return AuthenticateResult.Fail("invalid_token");

        Context.Items[typeof(IntegrationApplication)] = app;
        var identity = new ClaimsIdentity([new Claim("client_id", app.Id.ToString("D")), new Claim("scope", app.Scope)], Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!Request.IsHttps)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            return Response.WriteAsJsonAsync(new { error = "https_required" }, Context.RequestAborted);
        }
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
        Response.Headers.CacheControl = "no-store";
        return Response.WriteAsJsonAsync(new { error = "invalid_token" }, Context.RequestAborted);
    }
}

internal static class IntegrationRegistration
{
    /// <summary>保留现有用户认证默认方案，单独注册应用授权及每个来源的签发限流。</summary>
    internal static IServiceCollection AddIntegrationApplications(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.AddSingleton<IntegrationTokens>();
        services.AddScoped<IntegrationApplicationService>();
        services.AddScoped<IntegrationLatestReader>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, IntegrationAuthentication>(
            IntegrationTokens.Scheme, _ => { });
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(IntegrationTokens.TokenLimit, context =>
                RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "local",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 60, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
                    }));
        });
        return services;
    }
}
