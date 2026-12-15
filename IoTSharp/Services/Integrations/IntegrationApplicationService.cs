#nullable enable
using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IoTSharp.Services.Integrations;

internal sealed record IntegrationOwner(Guid TenantId, Guid? CustomerId, string ActorId);

/// <summary>只在创建和轮换响应中传递。避免结构化日志的默认字符串包含密钥。</summary>
public sealed class IntegrationCredential(Guid clientId, string clientSecret)
{
    public Guid ClientId { get; } = clientId;
    public string ClientSecret { get; } = clientSecret;
}

/// <summary>第三方应用的授权边界、凭据生命周期与审计。只从已核验的身份取得归属。</summary>
public sealed class IntegrationApplicationService(ApplicationDbContext db, OnlineDemoSettings demo)
{
    internal const string Scope = "device.latest.read";

    /// <summary>重新核验管理员当前成员关系，避免角色或租户已变更的旧登录令牌继续授权。</summary>
    internal async Task<IntegrationOwner?> ResolveOwnerAsync(ClaimsPrincipal principal,
        UserManager<IdentityUser> users, CancellationToken token)
    {
        if (demo.IsDemo(principal) || !UniqueId(principal, IoTSharpClaimTypes.Tenant, out var tenantId)
            || !UniqueId(principal, ClaimTypes.NameIdentifier, out _))
            return null;
        var user = await users.GetUserAsync(principal);
        if (user == null || await users.IsLockedOutAsync(user))
            return null;
        var tenantAdmin = principal.IsInRole(nameof(UserRole.TenantAdmin));
        var role = tenantAdmin ? nameof(UserRole.TenantAdmin) : nameof(UserRole.CustomerAdmin);
        if (!principal.IsInRole(role) || !await users.IsInRoleAsync(user, role))
            return null;
        var current = new ClaimsPrincipal(new ClaimsIdentity(await users.GetClaimsAsync(user)));
        if (!UniqueId(current, IoTSharpClaimTypes.Tenant, out var actual) || actual != tenantId)
            return null;

        Guid? customerId = null;
        if (!tenantAdmin)
        {
            if (!UniqueId(principal, IoTSharpClaimTypes.Customer, out var customer)
                || !UniqueId(current, IoTSharpClaimTypes.Customer, out var bound) || bound != customer)
                return null;
            customerId = customer;
        }
        return await ActiveAsync(tenantId, customerId, token) ? new(tenantId, customerId, user.Id) : null;
    }

    private static bool UniqueId(ClaimsPrincipal user, string type, out Guid id)
    {
        id = default;
        var ids = user.FindAll(type).Select(c => c.Value).Distinct().Take(2).ToArray();
        return ids.Length == 1 && Guid.TryParse(ids[0], out id) && id != Guid.Empty;
    }

    /// <summary>客户必须属于当前活动租户。演示租户不能创建或使用后台应用。</summary>
    internal async Task<bool> ActiveAsync(Guid tenantId, Guid? customerId, CancellationToken token)
    {
        if (tenantId == Guid.Empty || demo.AccountBinding?.DemoTenantId == tenantId
            || !await db.Tenant.AsNoTracking().AnyAsync(t => t.Id == tenantId && !t.Deleted, token))
            return false;
        return customerId == null || (customerId != Guid.Empty && await db.Customer.AsNoTracking()
            .AnyAsync(c => c.Id == customerId && !c.Deleted && EF.Property<Guid?>(c, "TenantId") == tenantId, token));
    }

    internal IQueryable<IntegrationApplication> Owned(IntegrationOwner owner)
        => db.IntegrationApplications.Where(a => a.TenantId == owner.TenantId && a.CustomerId == owner.CustomerId);

    /// <summary>首次创建返回一次明文。可选的本地引导回调必须成功封装凭据，才会提交应用与审计。</summary>
    internal async Task<IntegrationCredential> CreateAsync(IntegrationOwner owner, string name, CancellationToken token,
        Guid? fixedId = null, Action<IntegrationCredential>? beforeSave = null)
    {
        if (!await ActiveAsync(owner.TenantId, owner.CustomerId, token))
            throw new UnauthorizedAccessException();
        var app = new IntegrationApplication
        {
            Id = fixedId ?? Guid.NewGuid(), Name = name, Scope = Scope,
            TenantId = owner.TenantId, CustomerId = owner.CustomerId
        };
        var credential = NewSecret(app);
        db.IntegrationApplications.Add(app);
        Audit(app, "create", owner.ActorId);
        beforeSave?.Invoke(credential);
        await db.SaveChangesAsync(token);
        return credential;
    }

    /// <summary>轮换和禁用都撤销全部在途凭据版本，数据库并发标记防止旧请求覆盖禁用。</summary>
    internal async Task<IntegrationCredential?> ChangeAsync(IntegrationOwner owner, IntegrationApplication app,
        bool disable, CancellationToken token)
    {
        if (app.TenantId != owner.TenantId || app.CustomerId != owner.CustomerId || app.DisabledAtUtc != null)
            throw new UnauthorizedAccessException();
        IntegrationCredential? result = null;
        app.CredentialVersion = Guid.NewGuid();
        if (disable)
        {
            app.DisabledAtUtc = DateTime.UtcNow;
            app.SecretHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        }
        else
        {
            app.RotatedAtUtc = DateTime.UtcNow;
            result = NewSecret(app);
        }
        Audit(app, disable ? "disable" : "rotate", owner.ActorId);
        await db.SaveChangesAsync(token);
        return result;
    }

    private static IntegrationCredential NewSecret(IntegrationApplication app)
    {
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        app.SecretHash = Convert.ToHexString(Digest(secret));
        return new(app.Id, secret);
    }

    private static byte[] Digest(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    /// <summary>只比较服务端生成的 256 位随机密钥摘要。无效应用与错误凭据均向外报告 invalid_client。</summary>
    internal async Task<IntegrationApplication?> AuthenticateAsync(Guid id, string secret, CancellationToken token)
    {
        var app = await db.IntegrationApplications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, token);
        var hash = app?.SecretHash is { Length: 64 } hex ? Convert.FromHexString(hex) : new byte[32];
        if (!CryptographicOperations.FixedTimeEquals(hash, Digest(secret)) || app is null
            || app.DisabledAtUtc != null || app.Scope != Scope || !await ActiveAsync(app.TenantId, app.CustomerId, token))
            return null;
        return app;
    }

    /// <summary>只记录应用标识、操作人与固定动作。请求、令牌和设备值均不进入审计。</summary>
    internal void Audit(IntegrationApplication app, string action, string? actor = null)
    {
        db.AuditLog.Add(new AuditLog
        {
            TenantId = app.TenantId, CustomerId = app.CustomerId,
            ObjectType = ObjectType.IntegrationApplication, ObjectID = app.Id, ObjectName = app.Name,
            ActionName = action, UserId = actor ?? app.Id.ToString("D"),
            UserName = actor ?? "oauth2", ActionData = "{}", ActionResult = "success"
        });
    }
}
