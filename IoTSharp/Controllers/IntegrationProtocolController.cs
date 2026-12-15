#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Services.Integrations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IoTSharp.Controllers;

/// <summary>第三方机器凭据只用于签发短期令牌和读取授权设备，响应使用独立版本的原始 JSON。</summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IntegrationProtocolController(ApplicationDbContext db, IntegrationApplicationService applications,
    IntegrationTokens tokens, ILogger<IntegrationProtocolController> logger) : ControllerBase
{
    private static readonly string[] Attributes = ["Id", "plazaId", "laneNo", "stationId", "laneId"];
    private static readonly string[] Telemetry = ["version", "Id"];

    /// <summary>仅允许 HTTPS 表单和一份 Basic 客户端凭据，不接受用户密码或刷新令牌。</summary>
    [HttpPost("/oauth2/token")]
    [AllowAnonymous]
    [EnableRateLimiting(IntegrationTokens.TokenLimit)]
    [RequestSizeLimit(4096)]
    [RequestFormLimits(ValueCountLimit = 4, KeyLengthLimit = 64, ValueLengthLimit = 256)]
    public async Task<IActionResult> Token(CancellationToken token)
    {
        Response.Headers.Pragma = "no-cache";
        if (!Request.IsHttps || Request.QueryString.HasValue
            || !MediaTypeHeaderValue.TryParse(Request.ContentType, out var content)
            || !string.Equals(content.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "invalid_request" });
        IFormCollection form;
        try
        {
            form = await Request.ReadFormAsync(token);
        }
        catch (System.IO.InvalidDataException)
        {
            return BadRequest(new { error = "invalid_request" });
        }
        if (form.Any(p => p.Key is not ("grant_type" or "scope") || p.Value.Count != 1) || !form.ContainsKey("grant_type"))
            return BadRequest(new { error = "invalid_request" });
        if (form["grant_type"] != "client_credentials")
            return BadRequest(new { error = "unsupported_grant_type" });
        if (form.ContainsKey("scope") && form["scope"] != IntegrationApplicationService.Scope)
            return BadRequest(new { error = "invalid_scope" });

        var app = Basic(out var id, out var secret) ? await applications.AuthenticateAsync(id, secret, token) : null;
        if (app == null)
        {
            Response.Headers.WWWAuthenticate = "Basic realm=\"IoTSharp\"";
            return Unauthorized(new { error = "invalid_client" });
        }
        var access = tokens.Issue(app);
        applications.Audit(app, "token");
        await db.SaveChangesAsync(token);
        return Ok(new { access_token = access, token_type = "Bearer", expires_in = IntegrationTokens.LifetimeSeconds, scope = app.Scope });
    }

    private bool Basic(out Guid id, out string secret)
    {
        id = default;
        secret = string.Empty;
        var header = Request.Headers.Authorization;
        if (header.Count != 1 || !AuthenticationHeaderValue.TryParse(header[0], out var auth)
            || !auth.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)
            || auth.Parameter is not { Length: > 0 and <= 256 } encoded)
            return false;
        Span<byte> bytes = stackalloc byte[192];
        if (!Convert.TryFromBase64String(encoded, bytes, out var size) || size != 80 || bytes[36] != ':'
            || !Guid.TryParseExact(Encoding.ASCII.GetString(bytes[..36]), "D", out id) || id == Guid.Empty)
            return false;
        secret = Encoding.ASCII.GetString(bytes[37..size]);
        return secret.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    /// <summary>按设备 ID 排序读取授权范围内的一页。游标绑定客户端、凭据版本和测点选择，不接受调用方指定租户。</summary>
    [HttpGet("/api/v1/integrations/devices/latest")]
    [Authorize(AuthenticationSchemes = IntegrationTokens.Scheme)]
    public async Task<IActionResult> Latest([FromServices] IntegrationLatestReader reader, CancellationToken token)
    {
        if (HttpContext.Items[typeof(IntegrationApplication)] is not IntegrationApplication app
            || !User.HasClaim("scope", IntegrationApplicationService.Scope))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "insufficient_scope" });
        var query = Request.Query;
        var size = 200;
        if (query.Any(p => p.Key is not ("pageSize" or "cursor" or "attributeKeys" or "telemetryKeys") || p.Value.Count != 1)
            || (query.ContainsKey("pageSize") && (!int.TryParse(query["pageSize"], NumberStyles.None,
                CultureInfo.InvariantCulture, out size) || size is < 1 or > 200))
            || !Keys(query["attributeKeys"].FirstOrDefault(), Attributes, out var attributes)
            || !Keys(query["telemetryKeys"].FirstOrDefault(), Telemetry, out var telemetry)
            || (attributes.Length == 0 && telemetry.Length == 0))
            return BadRequest(new { error = "invalid_request" });

        var keys = string.Join(',', attributes) + "|" + string.Join(',', telemetry);
        var devices = db.Device.AsNoTracking().Where(d => !d.Deleted && d.TenantId == app.TenantId);
        if (app.CustomerId.HasValue)
            devices = devices.Where(d => d.CustomerId == app.CustomerId);
        if (query.ContainsKey("cursor"))
        {
            var cursor = tokens.ReadCursor(query["cursor"].ToString());
            if (cursor == null || cursor.Owner != IntegrationTokens.For(app) || cursor.Keys != keys)
                return BadRequest(new { error = "invalid_cursor" });
            var after = cursor.LastId;
            devices = devices.Where(d => d.Id.CompareTo(after) > 0);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var ids = await devices.OrderBy(d => d.Id).Select(d => d.Id).Take(size + 1).ToArrayAsync(deadline.Token);
            var pageIds = ids.Length > size ? ids[..size] : ids;
            var items = await reader.ReadAsync(pageIds, attributes, telemetry, deadline.Token);
            var nextCursor = ids.Length > size ? tokens.Next(app, pageIds[^1], keys) : null;
            applications.Audit(app, "latest");
            await db.SaveChangesAsync(deadline.Token);
            return Ok(new { items, nextCursor });
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // 存储故障不能伪装成设备没有上报，日志也不记录令牌、查询正文和返回值。
            logger.LogWarning("第三方应用 {ClientId} 获取最新值失败，异常类型 {ErrorType}", app.Id, ex.GetType().Name);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }
    }

    private static bool Keys(string? raw, string[] allowed, out string[] result)
    {
        result = raw switch
        {
            null => allowed,
            "" => [],
            _ => raw.Split(',', StringSplitOptions.TrimEntries)
        };
        return result.Length <= allowed.Length && result.Distinct(StringComparer.Ordinal).Count() == result.Length
            && result.All(key => allowed.Contains(key, StringComparer.Ordinal));
    }
}
