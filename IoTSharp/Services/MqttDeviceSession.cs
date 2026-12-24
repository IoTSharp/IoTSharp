using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp.Services;

/// <summary>只携带本次认证的设备归属、连接标识和凭据指纹，不缓存可重放的密码或证书私钥。</summary>
internal sealed class MqttDeviceSession
{
    internal Guid Connection { get; } = Guid.NewGuid();
    internal Device Device { get; }
    internal IdentityType IdentityType { get; }
    private readonly byte[] _credential;

    internal MqttDeviceSession(Device source)
    {
        Device = new Device
        {
            Id = source.Id, TenantId = source.TenantId, CustomerId = source.CustomerId,
            DeviceType = source.DeviceType, Name = source.Name, Timeout = source.Timeout
        };
        IdentityType = source.DeviceIdentity.IdentityType;
        _credential = Fingerprint(source.DeviceIdentity);
    }

    private static byte[] Fingerprint(DeviceIdentity identity) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            identity.Id, identity.IdentityType, identity.IdentityId, identity.IdentityValue
        }));

    /// <summary>从数据库按精确凭据认证一次，拒绝重复匹配及不完整的归属。证书连接不降级成密码认证。</summary>
    internal static async Task<Device> AuthenticateAsync(ApplicationDbContext db, string thumbprint,
        string username, string password, CancellationToken cancellation)
    {
        var key = thumbprint ?? username;
        if (string.IsNullOrWhiteSpace(key))
            return null;

        var candidates = await db.Device.AsNoTracking().WithActiveOwnership()
            .Include(d => d.DeviceIdentity).Include(d => d.Product)
            .Where(d => d.DeviceIdentity != null && d.DeviceIdentity.IdentityId == key
                && (thumbprint != null
                    ? d.DeviceIdentity.IdentityType == IdentityType.X509Certificate
                    : d.DeviceIdentity.IdentityType == IdentityType.AccessToken && string.IsNullOrEmpty(password)
                      || (password != null && password != "" && d.DeviceIdentity.IdentityValue == password
                          && (d.DeviceIdentity.IdentityType == IdentityType.DevicePassword
                              || d.DeviceIdentity.IdentityType == IdentityType.ProductToken))))
            .Take(2).ToListAsync(cancellation);

        if (candidates.Count == 0 && thumbprint == null && !string.IsNullOrWhiteSpace(password))
            return await EnrollAsync(db, username, password, cancellation);
        if (candidates.Count != 1)
            return null;

        var device = candidates[0];
        var identity = device.DeviceIdentity;
        if (identity.IdentityId != key)
            return null;
        if (thumbprint != null)
            return DeviceCertificateStore.TryRead(identity.IdentityValue, out var certificate)
                && !DeviceCertificateStore.IsRevoked(certificate) ? device : null;
        if (identity.IdentityType == IdentityType.AccessToken)
            return device;
        if (identity.IdentityValue != password)
            return null;
        if (identity.IdentityType == IdentityType.ProductToken &&
            (device.Name != username || device.Product?.ProductToken != password ||
             !await HasCurrentProductAsync(db, device, cancellation)))
            return null;
        return device;
    }

    /// <summary>产品密钥只允许在该产品归属内注册新设备，不能冒用已绑定其他凭据的设备。</summary>
    private static async Task<Device> EnrollAsync(ApplicationDbContext db, string name, string token,
        CancellationToken cancellation)
    {
        if (!MqttTopicAuthorization.IsSegment(name))
            return null;
        var products = await db.Products.AsTracking().Include(p => p.Tenant).Include(p => p.Customer)
            .Where(p => !p.Deleted && p.ProductToken == token && p.Tenant != null && !p.Tenant.Deleted
                && p.Customer != null && !p.Customer.Deleted && p.Customer.Tenant.Id == p.Tenant.Id
                && (p.DefaultIdentityType == IdentityType.ProductToken || p.DefaultIdentityType == IdentityType.DevicePassword))
            .Take(2).ToListAsync(cancellation);
        if (products.Count != 1 || products[0].ProductToken != token)
            return null;
        var product = products[0];
        if (await db.Device.AnyAsync(d => d.Product.Id == product.Id && d.Name == name, cancellation))
            return null;
        Device device = product.DefaultDeviceType == DeviceType.Gateway ? new Gateway() : new Device();
        device.Name = name;
        device.Tenant = product.Tenant;
        device.Customer = product.Customer;
        db.Device.Add(device);
        db.AfterCreateDevice(device, product.Id);
        db.EnsureDeviceIdentity(device, IdentityType.ProductToken, product);
        await db.SaveChangesAsync(cancellation);
        return device;
    }

    private static Task<bool> HasCurrentProductAsync(ApplicationDbContext db, Device device, CancellationToken cancellation) =>
        db.Products.AnyAsync(p => p.Id == device.Product.Id && !p.Deleted
            && p.Tenant.Id == device.TenantId && p.Customer.Id == device.CustomerId
            && (p.DefaultIdentityType == IdentityType.ProductToken || p.DefaultIdentityType == IdentityType.DevicePassword),
            cancellation);

    /// <summary>每次操作都复核原身份，设备删除、换租户、换客户、改类型、换密钥后旧连接立即失权。</summary>
    internal async Task<bool> IsCurrentAsync(ApplicationDbContext db, CancellationToken cancellation)
    {
        var current = await db.Device.AsNoTracking().WithActiveOwnership()
            .Where(d => d.Id == Device.Id && d.TenantId == Device.TenantId && d.CustomerId == Device.CustomerId
                && d.DeviceType == Device.DeviceType)
            .Select(d => new { d.Name, d.DeviceIdentity }).SingleOrDefaultAsync(cancellation);
        if (current?.DeviceIdentity == null || current.Name != Device.Name
            || !CryptographicOperations.FixedTimeEquals(_credential, Fingerprint(current.DeviceIdentity)))
            return false;
        if (IdentityType != IdentityType.ProductToken)
            return true;
        var token = await db.Device.Where(d => d.Id == Device.Id && !d.Product.Deleted
            && d.Product.Tenant.Id == Device.TenantId && d.Product.Customer.Id == Device.CustomerId
            && (d.Product.DefaultIdentityType == IdentityType.ProductToken || d.Product.DefaultIdentityType == IdentityType.DevicePassword))
            .Select(d => d.Product.ProductToken).SingleOrDefaultAsync(cancellation);
        return token != null && token == current.DeviceIdentity.IdentityValue;
    }
}
