using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Extensions;
using IoTSharp.Models;
using IoTSharp.Services;
using IoTSharp.Extensions.X509;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace IoTSharp.Controllers
{
    /// <summary>
    /// 平台内部设备证书管理。此控制器只处理设备和网关的内部认证证书，不处理浏览器 HTTPS 证书。
    /// </summary>
    [Route("api/[controller]")]
    [Authorize]
    [ApiController]
    public sealed class CertificatesController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly AppSettings _settings;
        private readonly ILogger<CertificatesController> _logger;
        private readonly MQTTService _mqttService;

        public CertificatesController(ApplicationDbContext context, IOptions<AppSettings> options, ILogger<CertificatesController> logger, MQTTService mqttService)
        {
            _context = context;
            _settings = options.Value;
            _logger = logger;
            _mqttService = mqttService;
        }

        /// <summary>
        /// 返回根证书概况、证书台账、统计和最近使用情况。系统管理员查看全平台，其余账号按设备范围隔离。
        /// </summary>
        [HttpGet("Overview")]
        [Authorize(Roles = nameof(UserRole.NormalUser) + "," + nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin) + "," + nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateOverviewDto>> Overview([FromQuery] CertificateQueryDto query)
        {
            query ??= new CertificateQueryDto();
            var root = BuildRootSummary();
            var devices = ApplyScope(_context.Device.AsNoTracking().Where(d => !d.Deleted));
            var allowedIds = await devices.Select(d => d.Id).ToListAsync();
            var identities = await _context.DeviceIdentities.AsNoTracking()
                .Include(c => c.Device)
                .ThenInclude(d => d.Customer)
                .Include(c => c.Device)
                .ThenInclude(d => d.Tenant)
                .Where(c => c.IdentityType == IdentityType.X509Certificate && allowedIds.Contains(c.DeviceId) && c.Device != null && !c.Device.Deleted)
                .ToListAsync();

            var lastActivity = await _context.AttributeLatest.AsNoTracking()
                .Where(a => allowedIds.Contains(a.DeviceId) && a.KeyName == Constants._LastActivityDateTime)
                .GroupBy(a => a.DeviceId)
                .Select(g => new { DeviceId = g.Key, LastUsedAtUtc = g.Max(a => a.DateTime) })
                .ToDictionaryAsync(a => a.DeviceId, a => (DateTime?)a.LastUsedAtUtc);

            var rows = identities.Select(identity => ToCertificateRow(identity, lastActivity)).ToList();
            if (!string.IsNullOrWhiteSpace(query.Status))
            {
                rows = rows.Where(row => string.Equals(row.Status, query.Status, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (!string.IsNullOrWhiteSpace(query.Profile))
            {
                rows = rows.Where(row => string.Equals(row.Profile, query.Profile, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                rows = rows.Where(row => row.DeviceName.Contains(query.Search, StringComparison.OrdinalIgnoreCase)
                    || row.Fingerprint.Contains(query.Search, StringComparison.OrdinalIgnoreCase)
                    || (row.CustomerName?.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
            }

            var pageSize = Math.Clamp(query.Limit <= 0 ? 20 : query.Limit, 10, 100);
            var offset = Math.Max(query.Offset, 0);
            var page = rows.OrderByDescending(row => row.LastUsedAtUtc ?? row.IssuedAtUtc ?? DateTime.MinValue)
                .Skip(offset).Take(pageSize).ToList();
            var active = rows.Count(row => row.Status == "active");
            var revoked = rows.Count(row => row.Status == "revoked");
            var expiring = rows.Count(row => row.Status == "active" && row.NotAfterUtc.HasValue && row.NotAfterUtc.Value <= DateTime.UtcNow.AddDays(30));
            var recent = rows.Where(row => row.LastUsedAtUtc.HasValue)
                .OrderByDescending(row => row.LastUsedAtUtc)
                .Take(8)
                .Select(row => new CertificateRecentUseDto
                {
                    DeviceId = row.DeviceId,
                    DeviceName = row.DeviceName,
                    Fingerprint = row.Fingerprint,
                    UsedAtUtc = row.LastUsedAtUtc.Value,
                    Profile = row.Profile,
                    Result = "已接入"
                }).ToList();

            return new ApiResult<CertificateOverviewDto>(ApiCode.Success, "OK", new CertificateOverviewDto
            {
                Root = root,
                CanManage = User.IsInRole(nameof(UserRole.SystemAdmin)),
                Total = rows.Count,
                Active = active,
                Revoked = revoked,
                ExpiringSoon = expiring,
                Rows = page,
                RecentUses = recent,
                ScopeLabel = User.IsInRole(nameof(UserRole.SystemAdmin)) ? "全平台" : User.IsInRole(nameof(UserRole.TenantAdmin)) ? "当前租户" : "当前客户"
            });
        }

        /// <summary>
        /// 初始化平台内部 CA 和 Broker 证书。此接口不影响浏览器 HTTPS 证书配置。
        /// </summary>
        [HttpPost("InitializeRoot")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public ApiResult InitializeRoot()
        {
            if (!_settings.MqttBroker.EnableTls)
            {
                return new ApiResult(ApiCode.NotEnableTls, "请先启用 MQTT 内部 TLS");
            }
            var hasRsaRoot = _settings.MqttBroker.CACertificate != null;
            var hasSm2Root = Sm2CertificateFactory.TryLoadAuthority(_settings.MqttBroker.Sm2CACertificateFile, _settings.MqttBroker.Sm2CAPrivateKeyFile) != null;
            if (hasRsaRoot && hasSm2Root)
            {
                return new ApiResult(ApiCode.AlreadyExists, "平台内部根证书已经存在");
            }

            var domain = _settings.MqttBroker.DomainName ?? Request.Host.ToString();
            if (!Uri.TryCreate(domain, UriKind.Absolute, out var uri))
            {
                return new ApiResult(ApiCode.InValidData, "内部证书域名配置无效");
            }

            try
            {
                var tenant = _context.GetTenant(User.GetTenantId());
                EnsureCertificateDirectories();
                var option = _settings.MqttBroker;
                string rsaThumbprint = null;
                if (!hasRsaRoot)
                {
                    var ca = uri.CreateCA(option.CACertificateFile, option.CAPrivateKeyFile);
                    ca.CreateBrokerTlsCert(uri.Host, Dns.GetHostAddresses(uri.Host).FirstOrDefault(), option.CertificateFile, option.PrivateKeyFile, tenant?.Email);
                    ca.LoadCAToRoot();
                    rsaThumbprint = ca.Thumbprint;
                }
                if (!hasSm2Root && option.EnableSm2Certificates)
                {
                    Sm2CertificateFactory.CreateRoot(
                        $"C=CN,CN={uri.Host},O=IoTSharp,OU=SM2-Device-CA",
                        option.Sm2CACertificateFile,
                        option.Sm2CAPrivateKeyFile);
                }
                return new ApiResult(ApiCode.Success, rsaThumbprint ?? "SM2 root initialized");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "初始化平台内部根证书失败");
                return new ApiResult(ApiCode.Exception, ex.Message);
            }
        }

        /// <summary>
        /// 为当前授权范围内的设备签发当前可用的 X.509 证书，并保留国密档案的扩展入口。
        /// </summary>
        [HttpPost("{deviceId:guid}/Issue")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateRowDto>> Issue(Guid deviceId, [FromBody] CertificateIssueRequest request)
        {
            if (!await CanAccessDeviceAsync(deviceId))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.NotFoundDevice, "设备不在当前账号范围内", null);
            }
            var profile = request?.Profile ?? "x509-rsa";
            if (!string.Equals(profile, "x509-rsa", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(profile, "sm2", StringComparison.OrdinalIgnoreCase))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "未知的设备证书档案", null);
            }
            if (string.Equals(profile, "sm2", StringComparison.OrdinalIgnoreCase)
                && Sm2CertificateFactory.TryLoadAuthority(_settings.MqttBroker.Sm2CACertificateFile, _settings.MqttBroker.Sm2CAPrivateKeyFile) == null)
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "SM2/SM3 根证书尚未初始化", null);
            }

            var device = await _context.Device.Include(d => d.Tenant).Include(d => d.Customer).Include(d => d.DeviceIdentity)
                .FirstAsync(d => d.Id == deviceId);
            var identity = device.DeviceIdentity ?? _context.EnsureDeviceIdentity(device, IdentityType.X509Certificate);
            if (identity.IdentityType == IdentityType.X509Certificate && !string.IsNullOrWhiteSpace(identity.IdentityId))
            {
                _mqttService.MarkCertificateRevoked(identity.IdentityId);
            }
            try
            {
                var issued = string.Equals(profile, "sm2", StringComparison.OrdinalIgnoreCase)
                    ? DeviceCertificateIssuer.IssueSm2(device, _settings.MqttBroker)
                    : DeviceCertificateIssuer.IssueX509(device, _settings.MqttBroker);
                using (issued.Certificate)
                {
                    identity.IdentityType = IdentityType.X509Certificate;
                    identity.IdentityId = issued.Certificate.Thumbprint;
                    identity.IdentityValue = DeviceCertificateStore.Serialize(new DeviceCertificateEnvelope
                    {
                        PrivateKey = issued.PrivateKey,
                        PublicKey = issued.PublicKey,
                                CertificateProfile = profile.ToLowerInvariant(),
                        IssuedAtUtc = issued.Certificate.NotBefore.ToUniversalTime().ToString("O"),
                        NotAfterUtc = issued.Certificate.NotAfter.ToUniversalTime().ToString("O"),
                        SerialNumber = issued.Certificate.SerialNumber
                    });
                }
                await _context.SaveChangesAsync();
                WriteAudit(device, "IssueCertificate", profile.ToLowerInvariant());
                return new ApiResult<CertificateRowDto>(ApiCode.Success, "OK", ToCertificateRow(identity, new Dictionary<Guid, DateTime?>()));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "签发设备证书失败。DeviceId={DeviceId}", deviceId);
                return new ApiResult<CertificateRowDto>(ApiCode.ExceptionDeviceIdentity, ex.Message, null);
            }
        }

        /// <summary>
        /// 吊销当前授权范围内的设备证书并记录原因。
        /// </summary>
        [HttpPost("{deviceId:guid}/Revoke")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateRowDto>> Revoke(Guid deviceId, [FromBody] CertificateRevokeRequest request)
        {
            var identity = await _context.DeviceIdentities.Include(c => c.Device).FirstOrDefaultAsync(c => c.DeviceId == deviceId && c.IdentityType == IdentityType.X509Certificate && c.Device != null && !c.Device.Deleted);
            if (identity == null)
            {
                return new ApiResult<CertificateRowDto>(ApiCode.CantFindObject, "未找到设备证书", null);
            }
            if (!DeviceCertificateStore.TryRead(identity.IdentityValue, out var envelope))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "证书载荷无法解析", null);
            }
            _mqttService.MarkCertificateRevoked(identity.IdentityId);
            envelope.RevokedAtUtc = DateTime.UtcNow.ToString("O");
            envelope.RevocationReason = string.IsNullOrWhiteSpace(request?.Reason) ? "管理员吊销" : request.Reason.Trim();
            identity.IdentityValue = DeviceCertificateStore.Serialize(envelope);
            await _context.SaveChangesAsync();
            WriteAudit(identity.Device, "RevokeCertificate", envelope.RevocationReason);
            return new ApiResult<CertificateRowDto>(ApiCode.Success, "OK", ToCertificateRow(identity, new Dictionary<Guid, DateTime?>()));
        }

        private IQueryable<Device> ApplyScope(IQueryable<Device> devices)
        {
            if (User.IsInRole(nameof(UserRole.SystemAdmin)))
            {
                return devices;
            }
            var profile = this.GetUserProfile();
            if (User.IsInRole(nameof(UserRole.TenantAdmin)))
            {
                return devices.Where(d => d.TenantId == profile.Tenant);
            }
            return devices.Where(d => d.TenantId == profile.Tenant && d.CustomerId == profile.Customer);
        }

        private async Task<bool> CanAccessDeviceAsync(Guid deviceId)
        {
            return await ApplyScope(_context.Device.AsNoTracking().Where(d => d.Id == deviceId && !d.Deleted)).AnyAsync();
        }

        private CertificateRootSummaryDto BuildRootSummary()
        {
            var certificate = _settings.MqttBroker.CACertificate;
            var sm2Authority = Sm2CertificateFactory.TryLoadAuthority(_settings.MqttBroker.Sm2CACertificateFile, _settings.MqttBroker.Sm2CAPrivateKeyFile);
            var sm2Ready = _settings.MqttBroker.EnableSm2Certificates && sm2Authority != null;
            if (certificate == null)
            {
                return new CertificateRootSummaryDto
                {
                    Enabled = _settings.MqttBroker.EnableTls,
                    Initialized = false,
                    Domain = _settings.MqttBroker.DomainName,
                    Supports = new[]
                    {
                        new CertificateCapabilityDto { Profile = "x509-rsa", Label = "X.509 / RSA", State = "planned", Detail = "初始化内部根证书后生成 X.509 RSA 设备签发根" },
                        new CertificateCapabilityDto { Profile = "sm2", Label = "国密 SM2 / SM3", State = sm2Ready ? "ready" : "planned", Detail = sm2Ready ? "平台已生成 SM2/SM3 内部根证书并可签发设备证书" : "初始化内部根证书后生成 SM2/SM3 设备签发根" }
                    }
                };
            }
            return new CertificateRootSummaryDto
            {
                Enabled = _settings.MqttBroker.EnableTls,
                Initialized = true,
                Domain = _settings.MqttBroker.DomainName,
                Subject = certificate.Subject,
                Issuer = certificate.Issuer,
                Thumbprint = certificate.Thumbprint,
                ValidFromUtc = certificate.NotBefore.ToUniversalTime(),
                ValidToUtc = certificate.NotAfter.ToUniversalTime(),
                SignatureAlgorithm = certificate.SignatureAlgorithm.FriendlyName ?? certificate.SignatureAlgorithm.Value,
                KeyAlgorithm = certificate.PublicKey.Oid?.FriendlyName ?? certificate.PublicKey.Oid?.Value,
                Supports = new[]
                {
                    new CertificateCapabilityDto { Profile = "x509-rsa", Label = "X.509 / RSA", State = "ready", Detail = "平台当前可直接签发和用于 MQTT 双向认证" },
                    new CertificateCapabilityDto { Profile = "sm2", Label = "国密 SM2 / SM3", State = sm2Ready ? "ready" : "planned", Detail = sm2Ready ? "平台已生成 SM2/SM3 内部根证书并可签发设备证书" : "初始化内部根证书后生成 SM2/SM3 设备签发根" }
                }
            };
        }

        private static CertificateRowDto ToCertificateRow(DeviceIdentity identity, IReadOnlyDictionary<Guid, DateTime?> lastActivity)
        {
            DeviceCertificateStore.TryRead(identity.IdentityValue, out var envelope);
            DateTime? Parse(string value) => DateTime.TryParse(value, out var result) ? result.ToUniversalTime() : null;
            lastActivity.TryGetValue(identity.DeviceId, out var lastUsed);
            var issuedAt = Parse(envelope?.IssuedAtUtc);
            var notAfter = Parse(envelope?.NotAfterUtc);
            if (envelope != null && (!issuedAt.HasValue || !notAfter.HasValue))
            {
                try
                {
                    using var certificate = X509Certificate2.CreateFromPem(envelope.PublicKey);
                    issuedAt ??= certificate.NotBefore.ToUniversalTime();
                    notAfter ??= certificate.NotAfter.ToUniversalTime();
                }
                catch
                {
                    // 旧版载荷可能只保存不可解析的 PEM，保留台账行并显示未知有效期。
                }
            }
            return new CertificateRowDto
            {
                IdentityId = identity.Id,
                DeviceId = identity.DeviceId,
                DeviceName = identity.Device?.Name ?? "未命名设备",
                DeviceType = identity.Device?.DeviceType.ToString(),
                CustomerName = identity.Device?.Customer?.Name,
                TenantName = identity.Device?.Tenant?.Name,
                Fingerprint = identity.IdentityId,
                Profile = envelope?.CertificateProfile ?? "x509-rsa",
                Status = DeviceCertificateStore.IsRevoked(envelope) ? "revoked" : "active",
                IssuedAtUtc = issuedAt,
                NotAfterUtc = notAfter,
                RevokedAtUtc = Parse(envelope?.RevokedAtUtc),
                RevocationReason = envelope?.RevocationReason,
                LastUsedAtUtc = lastUsed
            };
        }

        private void WriteAudit(Device device, string action, string result)
        {
            _context.AuditLog.Add(new AuditLog
            {
                TenantId = device.TenantId,
                CustomerId = device.CustomerId,
                UserId = User.GetUserId().ToString(),
                UserName = User.Identity?.Name,
                ObjectID = device.Id,
                ObjectName = device.Name,
                ObjectType = ObjectType.Device,
                ActionName = action,
                ActionResult = result,
                ActiveDateTime = DateTime.UtcNow
            });
            _context.SaveChanges();
        }

        private void EnsureCertificateDirectories()
        {
            foreach (var path in new[] { _settings.MqttBroker.CACertificateFile, _settings.MqttBroker.CAPrivateKeyFile, _settings.MqttBroker.Sm2CACertificateFile, _settings.MqttBroker.Sm2CAPrivateKeyFile, _settings.MqttBroker.CertificateFile, _settings.MqttBroker.PrivateKeyFile })
            {
                var file = new System.IO.FileInfo(path);
                if (file.Directory != null && !file.Directory.Exists)
                {
                    file.Directory.Create();
                }
            }
        }
    }

    public sealed class CertificateQueryDto
    {
        public int Offset { get; set; }
        public int Limit { get; set; } = 20;
        public string Status { get; set; }
        public string Profile { get; set; }
        public string Search { get; set; }
    }

    public sealed class CertificateIssueRequest
    {
        public string Profile { get; set; } = "x509-rsa";
    }

    public sealed class CertificateRevokeRequest
    {
        public string Reason { get; set; }
    }

    public sealed class CertificateOverviewDto
    {
        public CertificateRootSummaryDto Root { get; set; }
        public bool CanManage { get; set; }
        public string ScopeLabel { get; set; }
        public int Total { get; set; }
        public int Active { get; set; }
        public int Revoked { get; set; }
        public int ExpiringSoon { get; set; }
        public List<CertificateRowDto> Rows { get; set; }
        public List<CertificateRecentUseDto> RecentUses { get; set; }
    }

    public sealed class CertificateRootSummaryDto
    {
        public bool Enabled { get; set; }
        public bool Initialized { get; set; }
        public string Domain { get; set; }
        public string Subject { get; set; }
        public string Issuer { get; set; }
        public string Thumbprint { get; set; }
        public DateTime? ValidFromUtc { get; set; }
        public DateTime? ValidToUtc { get; set; }
        public string SignatureAlgorithm { get; set; }
        public string KeyAlgorithm { get; set; }
        public CertificateCapabilityDto[] Supports { get; set; }
    }

    public sealed class CertificateCapabilityDto
    {
        public string Profile { get; set; }
        public string Label { get; set; }
        public string State { get; set; }
        public string Detail { get; set; }
    }

    public sealed class CertificateRowDto
    {
        public Guid IdentityId { get; set; }
        public Guid DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string DeviceType { get; set; }
        public string CustomerName { get; set; }
        public string TenantName { get; set; }
        public string Fingerprint { get; set; }
        public string Profile { get; set; }
        public string Status { get; set; }
        public DateTime? IssuedAtUtc { get; set; }
        public DateTime? NotAfterUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
        public string RevocationReason { get; set; }
        public DateTime? LastUsedAtUtc { get; set; }
    }

    public sealed class CertificateRecentUseDto
    {
        public Guid DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string Fingerprint { get; set; }
        public string Profile { get; set; }
        public DateTime UsedAtUtc { get; set; }
        public string Result { get; set; }
    }
}
