using IoTSharp.Contracts;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp.Data.Extensions;

/// <summary>设备身份和设备资源共用的归属约束。缺少归属、租户不一致或父网关失效均不可用。</summary>
public static class DeviceAccess
{
    /// <summary>仅返回归属链完整的设备。保留查询形式以便调用方在数据库内继续限制操作范围。</summary>
    public static IQueryable<Device> WithActiveOwnership(this IQueryable<Device> devices) =>
        devices.Where(d => !d.Deleted && d.Id != Guid.Empty
            && d.Tenant != null && d.Tenant.Id != Guid.Empty && !d.Tenant.Deleted
            && d.Customer != null && d.Customer.Id != Guid.Empty && !d.Customer.Deleted
            && d.Customer.Tenant != null && d.Customer.Tenant.Id == d.TenantId
            && (EF.Property<Guid?>(d, "OwnerId") == null ||
                (d.Owner != null && !d.Owner.Deleted && d.Owner.DeviceType == DeviceType.Gateway
                 && d.Owner.Id != d.Id && d.Owner.TenantId == d.TenantId
                 && d.Owner.CustomerId == d.CustomerId)));

    /// <summary>在有效设备集合内按令牌精确匹配。数据库排序规则可能忽略大小写，返回前再次按原文核对。</summary>
    public static IQueryable<Device> ForAccessToken(this IQueryable<Device> devices, string token) =>
        devices.WithActiveOwnership().Where(d => d.DeviceIdentity != null
            && d.DeviceIdentity.IdentityType == IdentityType.AccessToken
            && d.DeviceIdentity.IdentityId == token);

    /// <summary>令牌必须只命中一个活动设备。返回的副本不携带凭据，避免调用方误序列化。</summary>
    public static async Task<Device> ResolveAccessTokenAsync(this IQueryable<Device> devices, string token,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;
        var results = await devices.AsNoTracking().ForAccessToken(token)
            .Select(d => new { Device = d, d.DeviceIdentity.IdentityId, Owner = d.Owner })
            .Take(2).ToListAsync(cancellationToken);
        if (results.Count != 1 || !string.Equals(results[0].IdentityId, token, StringComparison.Ordinal))
            return null;
        var device = results[0].Device;
        device.Owner = results[0].Owner;
        return device;
    }
}
