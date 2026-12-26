#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Services.Integrations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace IoTSharp.Controllers;

/// <summary>内网名单监控专用只读统计。固定授权范围、固定两个测点，不返回设备标识或原始值。</summary>
[ApiController]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ListVersionsController(ApplicationDbContext db, IntegrationLatestReader reader,
    IConfiguration config, IMemoryCache cache) : ControllerBase
{
    internal const string RouteName = "/api/v1/integrations/status-lists";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>使用独立的请求签名，禁止代理缓存或通过查询参数扩大范围。</summary>
    [HttpGet(RouteName)]
    [AllowAnonymous]
    public async Task<IActionResult> Get(CancellationToken token)
    {
        var section = config.GetSection("ProvinceListMonitor");
        var secret = section["Key"];
        if (secret is not { Length: >= 32 and <= 256 } ||
            !Guid.TryParse(section["TenantId"], out var tenant) || tenant == Guid.Empty) return NotFound();
        var customer = Guid.Empty;
        if (!string.IsNullOrEmpty(section["CustomerId"]) &&
            (!Guid.TryParse(section["CustomerId"], out customer) || customer == Guid.Empty)) return NotFound();
        string ts = Request.Headers["X-List-Time"].ToString(), nonce = Request.Headers["X-List-Nonce"].ToString();
        var now = DateTimeOffset.UtcNow;
        if (Request.QueryString.HasValue || !long.TryParse(ts, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds < now.ToUnixTimeSeconds()-60 || seconds > now.ToUnixTimeSeconds()+60
            || !Guid.TryParseExact(nonce, "N", out _)) return Unauthorized();
        var expected = Mac(secret, $"GET\n{RouteName}\n{ts}\n{nonce}");
        var supplied = Request.Headers["X-List-Signature"].ToString();
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(supplied))) return Unauthorized();
        if (!await Gate.WaitAsync(0, token)) return StatusCode(429);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (cache.TryGetValue(("list-nonce", nonce), out _)) return Unauthorized();
            cache.Set(("list-nonce", nonce), true, TimeSpan.FromMinutes(3));
            var key = ("list-coverage", tenant, customer);
            if (!cache.TryGetValue(key, out string? json) || json == null)
            {
                var ct = timeout.Token;
                var query = db.Device.AsNoTracking().Where(x => !x.Deleted && x.TenantId == tenant);
                if (customer != Guid.Empty) query = query.Where(x => x.CustomerId == customer);
                var ids = await query.OrderBy(x => x.Id).Select(x => x.Id).Take(10001).ToArrayAsync(ct);
                if (ids.Length > 10000 || ids.Distinct().Count() != ids.Length) return StatusCode(503);
                var points = new List<IntegrationDeviceLatest>();
                foreach (var page in ids.Chunk(200))
                    points.AddRange(await reader.ReadListVersions(page, ct));
                json = Aggregate(points, DateTimeOffset.UtcNow);
                cache.Set(key, json, TimeSpan.FromSeconds(45));
            }
            Response.Headers["X-List-Signature"] = Mac(secret, $"OK\n{nonce}\n{json}");
            return Content(json, "application/json", Encoding.UTF8);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return StatusCode(503); }
        finally { Gate.Release(); }
    }

    internal static string Mac(string secret, string text) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(text)));

    /// <summary>限已登记的车道，重复身份不计入覆盖率。过期、缺测、非法版本分别统计。</summary>
    internal static string Aggregate(IEnumerable<IntegrationDeviceLatest> rows, DateTimeOffset now)
    {
        var groups = rows.Where(x => x.Attributes.GetValueOrDefault("Id") is string id && id.Length == 10 &&
            id.StartsWith("650", StringComparison.Ordinal) && id[..7].All(char.IsAsciiDigit) &&
            id[7] is 'E' or 'X' && id[8..].All(char.IsAsciiDigit)).GroupBy(x => (string)x.Attributes["Id"]!).ToArray();
        var lanes = groups.Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        object Count(string field)
        {
            int stale = 0, missing = 0, invalid = 0;
            DateTime? received = null;
            var versions = new SortedDictionary<string,int>(StringComparer.Ordinal);
            foreach (var row in lanes)
            {
                if (!row.Telemetry.TryGetValue(field, out var point)) { missing++; continue; }
                var value = Convert.ToString(point.Value, CultureInfo.InvariantCulture);
                if (point.Timestamp > now.UtcDateTime.AddSeconds(15) ||
                    !DateTime.TryParseExact(value, "yyyyMMddHH", CultureInfo.InvariantCulture, DateTimeStyles.None, out var hour) ||
                    hour > now.UtcDateTime.AddHours(8)) { invalid++; continue; }
                if (point.Timestamp < now.UtcDateTime.AddMinutes(-3)) { stale++; continue; }
                if (received == null || received < point.Timestamp) received = point.Timestamp;
                versions[value!] = versions.GetValueOrDefault(value!) + 1;
            }
            return new { versions, stale, missing, invalid, received };
        }
        return JsonSerializer.Serialize(new { observed = now, lanes = lanes.Length, duplicate = groups.Length - lanes.Length,
            cpu = Count("cpuheadinfo"), obu = Count("obuheadinfo") });
    }
}
