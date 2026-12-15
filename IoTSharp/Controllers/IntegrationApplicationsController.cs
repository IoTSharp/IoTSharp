#nullable enable
using System;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Services.Integrations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IoTSharp.Controllers;

/// <summary>只允许为当前管理范围申请固定的只读权限，禁止在请求中指定归属或自行提权。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateIntegrationApplication(string Name);

/// <summary>租户或客户管理员管理自己的第三方应用，凭据仅在首次签发和轮换时返回。</summary>
[ApiController]
[Route("api/IntegrationApplications")]
[Authorize(Roles = nameof(UserRole.TenantAdmin) + "," + nameof(UserRole.CustomerAdmin))]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IntegrationApplicationsController(ApplicationDbContext db, UserManager<IdentityUser> users,
    IntegrationApplicationService applications) : ControllerBase
{
    private Task<IntegrationOwner?> OwnerAsync(CancellationToken token) =>
        Request.IsHttps ? applications.ResolveOwnerAsync(User, users, token) : Task.FromResult<IntegrationOwner?>(null);

    /// <summary>返回应用元数据和最近 50 条审计记录，不加载凭据字段。</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken token)
    {
        var owner = await OwnerAsync(token);
        if (owner is null)
            return Forbid();
        var rows = await applications.Owned(owner).AsNoTracking().OrderByDescending(a => a.CreatedAtUtc)
            .Select(a => new { clientId = a.Id, a.Name, a.Scope, enabled = a.DisabledAtUtc == null,
                a.CreatedAtUtc, a.RotatedAtUtc, a.DisabledAtUtc }).ToListAsync(token);
        var audit = await db.AuditLog.AsNoTracking().Where(a => a.TenantId == owner.TenantId
                && a.CustomerId == owner.CustomerId && a.ObjectType == ObjectType.IntegrationApplication)
            .OrderByDescending(a => a.ActiveDateTime).Take(50)
            .Select(a => new { clientId = a.ObjectID, action = a.ActionName, occurredAtUtc = a.ActiveDateTime, actorId = a.UserId })
            .ToListAsync(token);
        return Ok(new ApiResult<object>(new { applications = rows, audit }));
    }

    /// <summary>创建一个只读应用，返回一次性密钥。</summary>
    [HttpPost]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Create([FromBody] CreateIntegrationApplication request, CancellationToken token)
    {
        var owner = await OwnerAsync(token);
        if (owner is null)
            return Forbid();
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100 || name.Any(char.IsControl))
            return BadRequest(new ApiResult(ApiCode.InValidData, "请填写 1 至 100 个字符的应用名称。"));
        return Ok(new ApiResult<IntegrationCredential>(await applications.CreateAsync(owner, name, token)));
    }

    /// <summary>轮换密钥并撤销该应用的旧令牌。</summary>
    [HttpPost("{clientId:guid}/rotate")]
    public Task<IActionResult> Rotate(Guid clientId, CancellationToken token) => ChangeAsync(clientId, false, token);

    /// <summary>永久停用应用并撤销已有令牌。</summary>
    [HttpPost("{clientId:guid}/disable")]
    public Task<IActionResult> Disable(Guid clientId, CancellationToken token) => ChangeAsync(clientId, true, token);

    private async Task<IActionResult> ChangeAsync(Guid clientId, bool disable, CancellationToken token)
    {
        var owner = await OwnerAsync(token);
        if (owner is null)
            return Forbid();
        var app = await applications.Owned(owner).SingleOrDefaultAsync(a => a.Id == clientId, token);
        if (app is null)
            return NotFound(new ApiResult(ApiCode.DoNotAllow, "找不到该应用。"));
        if (app.DisabledAtUtc.HasValue)
            return Conflict(new ApiResult(ApiCode.DoNotAllow, "该应用已禁用。"));
        try
        {
            var credential = await applications.ChangeAsync(owner, app, disable, token);
            return disable ? Ok(new ApiResult<bool>(true)) : Ok(new ApiResult<IntegrationCredential>(credential!));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new ApiResult(ApiCode.DoNotAllow, "应用状态已经改变，请刷新后重试。"));
        }
    }
}
