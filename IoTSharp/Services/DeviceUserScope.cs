using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using System;
using System.Linq;
using System.Security.Claims;

namespace IoTSharp.Services;

/// <summary>从单一认证身份构造设备范围。角色决定操作，租户与客户声明决定资源集合。</summary>
internal readonly record struct DeviceUserScope(Guid Tenant, Guid Customer, bool TenantWide, bool CanManage, bool Global)
{
    internal static DeviceUserScope From(ClaimsPrincipal principal)
    {
        var identities = principal?.Identities.Where(i => i.IsAuthenticated).ToArray();
        if (identities is not { Length: > 0 })
            return default;
        bool Has(UserRole role) => principal.IsInRole(role.ToString());
        if (Has(UserRole.SystemAdmin))
        {
            var tenantValue = identities.SelectMany(identity => identity.FindAll(IoTSharpClaimTypes.Tenant))
                .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).SingleOrDefault();
            var customerValue = identities.SelectMany(identity => identity.FindAll(IoTSharpClaimTypes.Customer))
                .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).SingleOrDefault();
            return new(Guid.TryParse(tenantValue, out var systemTenant) ? systemTenant : Guid.Empty,
                Guid.TryParse(customerValue, out var systemCustomer) ? systemCustomer : Guid.Empty,
                true, true, true);
        }
        var tenantWide = Has(UserRole.TenantAdmin);
        var manage = tenantWide || Has(UserRole.CustomerAdmin);
        if ((!manage && !Has(UserRole.NormalUser)) || !TryId(IoTSharpClaimTypes.Tenant, out var tenant))
            return default;
        if (!TryId(IoTSharpClaimTypes.Customer, out var customer)
            && (!tenantWide || identities.SelectMany(identity => identity.Claims)
                .Any(claim => claim.Type == IoTSharpClaimTypes.Customer)))
            return default;
        return new(tenant, customer, tenantWide, manage, false);

        bool TryId(string type, out Guid id)
        {
            id = Guid.Empty;
            var values = identities.SelectMany(identity => identity.FindAll(type))
                .Select(claim => claim.Value).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return values is [var value]
                && Guid.TryParse(value, out id) && id != Guid.Empty;
        }
    }

    /// <summary>查询前施加范围。无有效身份时返回空查询，不允许调用方自行降级为全量查询。</summary>
    internal IQueryable<Device> Filter(ApplicationDbContext db, bool manage = false)
    {
        if ((!Global && Tenant == Guid.Empty) || (manage && !CanManage))
            return db.Device.Where(_ => false);
        if (Global)
            return db.Device.WithActiveOwnership();
        var tenant = Tenant;
        var customer = Customer;
        var query = db.Device.WithActiveOwnership().Where(d => d.TenantId == tenant);
        return TenantWide ? query : query.Where(d => d.CustomerId == customer);
    }

    internal Guid SelectCustomer(Guid requested) =>
        Global || (TenantWide && requested != Guid.Empty) ? requested : Customer;
}
