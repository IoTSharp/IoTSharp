#nullable enable annotations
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
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using CertificateFile = System.IO.File;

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
        private static readonly object RootInitializationGate = new();
        private readonly ApplicationDbContext _context;
        private readonly AppSettings _settings;
        private readonly ILogger<CertificatesController> _logger;
        private readonly MQTTService _mqttService;
        private readonly SystemCertificateSettings _certificateSettings;

        public CertificatesController(ApplicationDbContext context, IOptions<AppSettings> options, ILogger<CertificatesController> logger, MQTTService mqttService, SystemCertificateSettings certificateSettings)
        {
            _context = context;
            _settings = options.Value;
            _logger = logger;
            _mqttService = mqttService;
            _certificateSettings = certificateSettings;
        }

        /// <summary>
        /// 返回根证书概况、证书台账、统计和最近使用情况。系统管理员查看全平台，其余账号按设备范围隔离。
        /// </summary>
        [HttpGet("Overview")]
        [Authorize(Roles = nameof(UserRole.NormalUser) + "," + nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin) + "," + nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateOverviewDto>> Overview([FromQuery] CertificateQueryDto query, CancellationToken cancellationToken = default)
        {
            query ??= new CertificateQueryDto();
            var root = BuildRootSummary();
            var devices = ApplyScope(_context.Device.AsNoTracking().Where(d => !d.Deleted));
            var allowedIds = devices.Select(d => d.Id);
            var scopedIdentities = _context.DeviceIdentities.AsNoTracking()
                .Where(c => c.IdentityType == IdentityType.X509Certificate && allowedIds.Contains(c.DeviceId)
                    && c.IdentityValue != null && c.IdentityValue != "");
            var identities = await scopedIdentities
                .Include(c => c.Device)
                .ThenInclude(d => d.Customer)
                .Include(c => c.Device)
                .ThenInclude(d => d.Tenant)
                .ToListAsync(cancellationToken);

            var scopedEvents = ApplyAuditScope(_context.AuditLog.AsNoTracking()
                .Where(a => a.ObjectType == ObjectType.Device && a.ActionName == MQTTService.CertificateAuthenticationAction
                    && a.ActionData != null && allowedIds.Contains(a.ObjectID)));
            var lastUses = await (from entry in scopedEvents
                                  join identity in scopedIdentities
                                      on new { DeviceId = entry.ObjectID, Fingerprint = entry.ActionData }
                                      equals new { identity.DeviceId, Fingerprint = identity.IdentityId }
                                  group entry by new { entry.ObjectID, entry.ActionData } into certificates
                                  select new
                                  {
                                      certificates.Key.ObjectID,
                                      certificates.Key.ActionData,
                                      UsedAtUtc = certificates.Max(a => a.ActiveDateTime)
                                  }).ToDictionaryAsync(
                                      a => (a.ObjectID, a.ActionData),
                                      a => DateTime.SpecifyKind(a.UsedAtUtc, DateTimeKind.Utc),
                                      cancellationToken);

            var allRows = identities.Select(identity => ToCertificateRow(identity,
                lastUses.TryGetValue((identity.DeviceId, identity.IdentityId), out var usedAt) ? usedAt : null)).ToList();
            IEnumerable<CertificateRowDto> filteredRows = allRows;
            if (!string.IsNullOrWhiteSpace(query.Status))
            {
                filteredRows = filteredRows.Where(row => string.Equals(row.Status, query.Status, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(query.Profile))
            {
                filteredRows = filteredRows.Where(row => string.Equals(row.Profile, query.Profile, StringComparison.OrdinalIgnoreCase));
            }
            if (!string.IsNullOrWhiteSpace(query.Search))
            {
                var search = query.Search.Trim();
                filteredRows = filteredRows.Where(row => row.DeviceName.Contains(search, StringComparison.OrdinalIgnoreCase)
                    || (row.Fingerprint?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (row.CustomerName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (row.TenantName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var rows = filteredRows.ToList();
            var pageSize = Math.Clamp(query.Limit <= 0 ? 20 : query.Limit, 10, 100);
            var offset = Math.Max(query.Offset, 0);
            var page = rows.OrderByDescending(row => row.LastUsedAtUtc ?? row.IssuedAtUtc ?? DateTime.MinValue)
                .ThenBy(row => row.IdentityId).Skip(offset).Take(pageSize).ToList();
            var active = allRows.Count(row => row.Status == "active");
            var revoked = allRows.Count(row => row.Status == "revoked");
            var expiring = allRows.Count(row => row.Status == "active" && row.NotAfterUtc.HasValue && row.NotAfterUtc.Value <= DateTime.UtcNow.AddDays(30));
            var events = await scopedEvents.OrderByDescending(a => a.ActiveDateTime).ThenByDescending(a => a.Id)
                .Take(8)
                .Select(a => new { a.ObjectID, a.ObjectName, a.ActionData, a.ActionResult, a.ActiveDateTime })
                .ToListAsync(cancellationToken);
            var profiles = allRows.ToDictionary(row => (row.DeviceId, row.Fingerprint), row => row.Profile);
            var recent = events.Select(entry => new CertificateRecentUseDto
            {
                DeviceId = entry.ObjectID,
                DeviceName = entry.ObjectName,
                Fingerprint = entry.ActionData,
                UsedAtUtc = DateTime.SpecifyKind(entry.ActiveDateTime, DateTimeKind.Utc),
                Profile = profiles.GetValueOrDefault((entry.ObjectID, entry.ActionData)),
                Result = entry.ActionResult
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

        /// <summary>查找可由系统管理员签发证书的设备和网关。</summary>
        [HttpGet("Targets")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<List<CertificateTargetDto>>> Targets([FromQuery, MaxLength(256)] string? search = null,
            CancellationToken cancellationToken = default)
        {
            var devices = _context.Device.AsNoTracking().Where(d => !d.Deleted);
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToUpperInvariant();
                var idMatches = Guid.TryParse(term, out var deviceId);
                devices = devices.Where(d => (idMatches && d.Id == deviceId)
                    || d.Name.ToUpper().Contains(term)
                    || d.Tenant.Name.ToUpper().Contains(term)
                    || d.Customer.Name.ToUpper().Contains(term));
            }
            var rows = await devices.Select(d => new
                {
                    d.Id,
                    d.Name,
                    d.DeviceType,
                    TenantName = d.Tenant.Name,
                    CustomerName = d.Customer.Name,
                    Fingerprint = d.DeviceIdentity != null && d.DeviceIdentity.IdentityType == IdentityType.X509Certificate
                        && d.DeviceIdentity.IdentityValue != null && d.DeviceIdentity.IdentityValue != "" ? d.DeviceIdentity.IdentityId : null
                }).OrderBy(d => d.Fingerprint != null).ThenBy(d => d.Name).ThenBy(d => d.Id)
                .Take(30).ToListAsync(cancellationToken);
            return new ApiResult<List<CertificateTargetDto>>(ApiCode.Success, "OK", rows.Select(row => new CertificateTargetDto(
                row.Id, row.Name, row.DeviceType.ToString(), row.TenantName, row.CustomerName, row.Fingerprint)).ToList());
        }

        /// <summary>
        /// 初始化平台内部 CA 和 Broker 证书。此接口不影响浏览器 HTTPS 证书配置。
        /// </summary>
        [HttpPost("InitializeRoot")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public ApiResult InitializeRoot() => InitializeRootCertificates(_settings.MqttBroker, Request.Host.Host, _logger);

        /// <summary>
        /// 按平台域名启用内部 MQTT TLS，并初始化证书材料。监听器会在服务重启后使用新配置。
        /// </summary>
        [HttpPost("EnableTls")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public ApiResult<CertificateTlsSettingsDto> EnableTls([FromBody] CertificateTlsEnableRequest request)
        {
            if (!TryNormalizeDomain(request.Domain, out var domain))
            {
                return new ApiResult<CertificateTlsSettingsDto>(ApiCode.InValidData, "请输入有效的 MQTT 服务域名，例如 iotsharp.online", null);
            }

            var broker = _settings.MqttBroker;
            lock (RootInitializationGate)
            {
                var saved = _certificateSettings.Read();
                if (saved is { EnableTls: true } && saved.DomainName != domain)
                {
                    return new ApiResult<CertificateTlsSettingsDto>(ApiCode.AlreadyExists, "已保存其他域名。请先按现有证书轮换流程更新 Broker 证书。", null);
                }

                if (broker.TlsPort is < 1 or > 65535 || broker.TlsPort == broker.Port)
                {
                    return new ApiResult<CertificateTlsSettingsDto>(ApiCode.InValidData, "请为 MQTT TLS 配置独立的有效端口", null);
                }

                var useConfiguredPaths = saved?.UseConfiguredPaths ?? (!IsMissing(RsaCertificatePaths(broker))
                    || broker.EnableSm2Certificates && !IsMissing(Sm2CertificatePaths(broker)));
                var pending = new MqttBrokerSetting
                {
                    EnableTls = true,
                    DomainName = domain,
                    EnableSm2Certificates = broker.EnableSm2Certificates,
                    CACertificateFile = broker.CACertificateFile,
                    CAPrivateKeyFile = broker.CAPrivateKeyFile,
                    CertificateFile = broker.CertificateFile,
                    PrivateKeyFile = broker.PrivateKeyFile,
                    Sm2CACertificateFile = broker.Sm2CACertificateFile,
                    Sm2CAPrivateKeyFile = broker.Sm2CAPrivateKeyFile
                };
                if (!useConfiguredPaths)
                {
                    _certificateSettings.ApplyPersistentPaths(pending);
                }

                try
                {
                    var host = new Uri(domain).IdnHost;
                    if (!IsMissing(RsaCertificatePaths(pending)) && !HasValidRsaCertificates(pending, host))
                    {
                        return new ApiResult<CertificateTlsSettingsDto>(ApiCode.InValidData, "现有 Broker 证书无效或不覆盖该域名", null);
                    }
                    var initialized = InitializeRootCertificates(pending, host, _logger);
                    if (initialized.Code != (int)ApiCode.Success && (initialized.Code != (int)ApiCode.AlreadyExists
                        || pending.EnableSm2Certificates && !HasValidSm2Authority(pending)))
                    {
                        return new ApiResult<CertificateTlsSettingsDto>((ApiCode)initialized.Code, initialized.Msg, null);
                    }

                    _certificateSettings.Save(domain, useConfiguredPaths);
                    var restartRequired = !broker.EnableTls || broker.DomainName != domain
                        || initialized.Code == (int)ApiCode.Success;
                    return new ApiResult<CertificateTlsSettingsDto>(ApiCode.Success,
                        restartRequired ? "内部 TLS 配置已保存，重启 IoTSharp 服务后生效" : "内部 TLS 已配置", new CertificateTlsSettingsDto
                        {
                            Enabled = true,
                            Domain = domain,
                            RestartRequired = restartRequired
                        });
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "保存内部 TLS 配置失败");
                    return new ApiResult<CertificateTlsSettingsDto>(ApiCode.Exception, "内部 TLS 配置保存失败，请检查证书和服务状态", null);
                }
            }
        }

        internal static bool TryNormalizeDomain(string? value, out string normalized)
        {
            normalized = null;
            var candidate = value?.Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(candidate)
                || Uri.CheckHostName(candidate) != UriHostNameType.Dns
                || !Uri.TryCreate($"mqtts://{candidate}", UriKind.Absolute, out var uri))
            {
                return false;
            }

            var host = uri.IdnHost.ToLowerInvariant();
            if (host.Length > 253 || host.Split('.').Any(label => label.Length is < 1 or > 63
                || label[0] == '-' || label[^1] == '-' || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')))
            {
                return false;
            }

            normalized = $"mqtts://{host}";
            return true;
        }

        /// <summary>初始化配置中完全缺失的证书文件；已有或不完整的证书材料保持原样。</summary>
        internal static ApiResult InitializeRootCertificates(MqttBrokerSetting broker, string host, ILogger logger)
        {
            lock (RootInitializationGate)
            {
                var rsaPaths = RsaCertificatePaths(broker);
                var sm2Paths = Sm2CertificatePaths(broker);
                var createRsa = IsMissing(rsaPaths);
                var createSm2 = broker.EnableSm2Certificates && IsMissing(sm2Paths);
                if (!broker.EnableTls)
                {
                    return new ApiResult(ApiCode.NotEnableTls, "请先启用 MQTT 内部 TLS");
                }
                if (!createRsa && !createSm2)
                {
                    return new ApiResult(ApiCode.AlreadyExists, "平台内部 CA 文件已存在，请核对证书和私钥");
                }
                if (!Uri.TryCreate(broker.DomainName ?? $"mqtts://{host}", UriKind.Absolute, out var uri)
                    || uri.HostNameType == UriHostNameType.Unknown || string.IsNullOrWhiteSpace(uri.Host))
                {
                    return new ApiResult(ApiCode.InValidData, "内部证书域名配置无效");
                }
                try
                {
                    var configuredPaths = broker.EnableSm2Certificates ? rsaPaths.Concat(sm2Paths) : rsaPaths;
                    if (configuredPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Count()
                            != (broker.EnableSm2Certificates ? 6 : 4))
                    {
                        return new ApiResult(ApiCode.InValidData, "每个内部证书和私钥必须使用独立路径");
                    }
                    if (!createRsa && !HasValidRsaCertificates(broker)
                        || broker.EnableSm2Certificates && !createSm2 && !HasValidSm2Authority(broker))
                    {
                        return new ApiResult(ApiCode.InValidData, "已有 CA 文件不完整或无效，请先修复部署配置");
                    }
                    return InitializeCertificateFiles(uri, createRsa ? rsaPaths : [], createSm2 ? sm2Paths : [], logger);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "初始化平台内部根证书失败");
                    return new ApiResult(ApiCode.Exception, "内部根证书初始化失败，请核对 CA 配置和服务日志");
                }
            }
        }

        /// <summary>
        /// 为设备签发 RSA 或 SM2/SM3 客户端证书，换发时核对当前证书指纹。
        /// </summary>
        [HttpPost("{deviceId:guid}/Issue")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateRowDto>> Issue(Guid deviceId, [FromBody] CertificateIssueRequest request,
            CancellationToken cancellationToken = default)
        {
            var device = await ApplyScope(_context.Device.Where(d => !d.Deleted))
                .Include(d => d.Tenant).Include(d => d.Customer).Include(d => d.DeviceIdentity)
                .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
            if (device == null)
            {
                return new ApiResult<CertificateRowDto>(ApiCode.NotFoundDevice, "设备不在当前账号范围内", null);
            }
            var profile = request?.Profile?.Trim().ToLowerInvariant() ?? "x509-rsa";
            if (profile is not ("x509-rsa" or "sm2"))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "未知的设备证书档案", null);
            }
            var broker = _settings.MqttBroker;
            if (profile == "sm2" && (!broker.EnableSm2Certificates || !CertificateFile.Exists(broker.Sm2CACertificateFile)
                    || !CertificateFile.Exists(broker.Sm2CAPrivateKeyFile)))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "SM2/SM3 CA 不可用", null);
            }

            var identity = device.DeviceIdentity;
            var oldFingerprint = identity?.IdentityType == IdentityType.X509Certificate && !string.IsNullOrWhiteSpace(identity.IdentityValue)
                ? identity.IdentityId : null;
            if (!string.Equals(oldFingerprint, request?.ExpectedFingerprint?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return StaleCertificate();
            }
            var previousCertificate = oldFingerprint == null ? null : ToCertificateRow(identity);
            try
            {
                var issued = profile == "sm2"
                    ? DeviceCertificateIssuer.IssueSm2(device, broker)
                    : DeviceCertificateIssuer.IssueX509(device, broker);
                using (issued.Certificate)
                {
                    identity ??= _context.EnsureDeviceIdentity(device, IdentityType.X509Certificate);
                    DeviceCertificateStore.SetIssuedCertificate(identity, issued, profile);
                }
                AddAudit(_context, User, device, previousCertificate == null ? "IssueCertificate" : "ReissueCertificate", "已签发",
                    new { Certificate = ToCertificateRow(identity), PreviousCertificate = previousCertificate });
                await _context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                return StaleCertificate();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "签发设备证书失败。DeviceId={DeviceId}", deviceId);
                return new ApiResult<CertificateRowDto>(ApiCode.ExceptionDeviceIdentity, "设备证书签发失败，请核对 CA 配置和服务日志", null);
            }
            if (oldFingerprint != null)
            {
                await DisconnectCertificateAsync(_mqttService, _logger, oldFingerprint);
            }
            return new ApiResult<CertificateRowDto>(ToCertificateRow(identity));
        }

        /// <summary>
        /// 吊销当前授权范围内的设备证书并记录原因。
        /// </summary>
        [HttpPost("{deviceId:guid}/Revoke")]
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        public async Task<ApiResult<CertificateRowDto>> Revoke(Guid deviceId, [FromBody] CertificateRevokeRequest request,
            CancellationToken cancellationToken = default)
        {
            var device = await ApplyScope(_context.Device.Where(d => !d.Deleted))
                .Include(d => d.Tenant).Include(d => d.Customer).Include(d => d.DeviceIdentity)
                .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
            var identity = device?.DeviceIdentity;
            if (identity == null || identity.IdentityType != IdentityType.X509Certificate || string.IsNullOrWhiteSpace(identity.IdentityValue))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.CantFindObject, "未找到设备证书", null);
            }
            if (!string.Equals(identity.IdentityId, request?.ExpectedFingerprint?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return StaleCertificate();
            }
            if (!DeviceCertificateStore.TryRead(identity.IdentityValue, out var envelope))
            {
                return new ApiResult<CertificateRowDto>(ApiCode.InValidData, "证书载荷无法解析", null);
            }
            if (!DeviceCertificateStore.IsRevoked(envelope))
            {
                envelope.RevokedAtUtc = DateTime.UtcNow.ToString("O");
                envelope.RevocationReason = string.IsNullOrWhiteSpace(request?.Reason) ? "管理员吊销" : request.Reason.Trim();
                identity.IdentityValue = DeviceCertificateStore.Serialize(envelope);
                AddAudit(_context, User, device, "RevokeCertificate", "已吊销", ToCertificateRow(identity));
                try
                {
                    await _context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return StaleCertificate();
                }
            }
            await DisconnectCertificateAsync(_mqttService, _logger, identity.IdentityId);
            return new ApiResult<CertificateRowDto>(ToCertificateRow(identity));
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

        private IQueryable<AuditLog> ApplyAuditScope(IQueryable<AuditLog> audit)
        {
            if (User.IsInRole(nameof(UserRole.SystemAdmin)))
            {
                return audit;
            }
            var profile = this.GetUserProfile();
            return User.IsInRole(nameof(UserRole.TenantAdmin))
                ? audit.Where(entry => entry.TenantId == profile.Tenant)
                : audit.Where(entry => entry.TenantId == profile.Tenant && entry.CustomerId == profile.Customer);
        }

        private static ApiResult<CertificateRowDto> StaleCertificate() =>
            new ApiResult<CertificateRowDto>(ApiCode.InValidData, "设备证书已变化，请刷新列表后重试", null);

        internal static async Task DisconnectCertificateAsync(MQTTService mqtt, ILogger logger, string fingerprint)
        {
            try
            {
                await mqtt.DisconnectCertificateSessionsAsync(fingerprint);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "无法立即断开已失效证书的 MQTT 会话。Fingerprint={Fingerprint}", fingerprint);
            }
        }

        private CertificateRootSummaryDto BuildRootSummary()
        {
            var broker = _settings.MqttBroker;
            var saved = _certificateSettings.Read();
            var restartRequired = saved is { EnableTls: true }
                && (!broker.EnableTls || !string.Equals(broker.DomainName, saved.DomainName, StringComparison.OrdinalIgnoreCase));
            var rsaPaths = RsaCertificatePaths(broker);
            var sm2Paths = Sm2CertificatePaths(broker);
            using var certificate = LoadPublicCertificate(broker.CACertificateFile);
            using var serverCertificate = LoadPublicCertificate(broker.CertificateFile);
            using var sm2Certificate = LoadPublicCertificate(broker.Sm2CACertificateFile);
            var rsaReady = certificate != null && CertificateFile.Exists(broker.CAPrivateKeyFile);
            var rsaFilesValid = rsaReady && serverCertificate != null && CertificateFile.Exists(broker.PrivateKeyFile);
            var sm2Ready = broker.EnableSm2Certificates && sm2Certificate != null && CertificateFile.Exists(broker.Sm2CAPrivateKeyFile);
            var canInitialize = broker.EnableTls
                && (IsMissing(rsaPaths) || rsaFilesValid)
                && (!broker.EnableSm2Certificates || IsMissing(sm2Paths) || sm2Ready)
                && (IsMissing(rsaPaths) || broker.EnableSm2Certificates && IsMissing(sm2Paths));
            return new CertificateRootSummaryDto
            {
                Enabled = broker.EnableTls,
                Initialized = rsaFilesValid && (!broker.EnableSm2Certificates || sm2Ready),
                CanInitialize = User.IsInRole(nameof(UserRole.SystemAdmin)) && canInitialize,
                CanEnable = User.IsInRole(nameof(UserRole.SystemAdmin)) && !broker.EnableTls && !restartRequired,
                RestartRequired = restartRequired,
                Domain = saved?.DomainName ?? broker.DomainName,
                Subject = certificate?.Subject,
                Issuer = certificate?.Issuer,
                Thumbprint = certificate?.Thumbprint,
                ValidFromUtc = certificate?.NotBefore.ToUniversalTime(),
                ValidToUtc = certificate?.NotAfter.ToUniversalTime(),
                SignatureAlgorithm = certificate?.SignatureAlgorithm.FriendlyName ?? certificate?.SignatureAlgorithm.Value,
                KeyAlgorithm = certificate?.PublicKey.Oid?.FriendlyName ?? certificate?.PublicKey.Oid?.Value,
                Supports =
                [
                    new CertificateCapabilityDto
                    {
                        Profile = "x509-rsa", Label = "X.509 / RSA", State = rsaReady && broker.EnableTls ? "ready" : "planned",
                        Detail = rsaReady && broker.EnableTls ? "已配置 RSA 签发材料。" : "启用 MQTT 内部 TLS 并初始化 RSA 签发材料。"
                    },
                    new CertificateCapabilityDto
                    {
                        Profile = "sm2", Label = "国密 SM2 / SM3", State = sm2Ready ? "ready" : "planned",
                        Detail = sm2Ready ? "已配置 SM2/SM3 签发材料。当前 MQTT 入口只接受 RSA 客户端证书。" : "启用国密档案并初始化 SM2/SM3 签发材料。"
                    }
                ]
            };
        }

        internal static CertificateRowDto ToCertificateRow(DeviceIdentity identity, DateTime? lastUsed = null)
        {
            DeviceCertificateStore.TryRead(identity.IdentityValue, out var envelope);
            DateTime? Parse(string value) => DateTime.TryParse(value, out var result) ? result.ToUniversalTime() : null;
            var issuedAt = Parse(envelope?.IssuedAtUtc);
            var notAfter = Parse(envelope?.NotAfterUtc);
            var serialNumber = envelope?.SerialNumber;
            if (envelope != null && (!issuedAt.HasValue || !notAfter.HasValue))
            {
                try
                {
                    using var certificate = X509Certificate2.CreateFromPem(envelope.PublicKey);
                    issuedAt ??= certificate.NotBefore.ToUniversalTime();
                    notAfter ??= certificate.NotAfter.ToUniversalTime();
                    serialNumber ??= certificate.SerialNumber;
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
                Status = DeviceCertificateStore.IsRevoked(envelope) ? "revoked"
                    : notAfter == null ? "unknown" : notAfter <= DateTime.UtcNow ? "expired" : "active",
                SerialNumber = serialNumber,
                IssuedAtUtc = issuedAt,
                NotAfterUtc = notAfter,
                RevokedAtUtc = Parse(envelope?.RevokedAtUtc),
                RevocationReason = envelope?.RevocationReason,
                LastUsedAtUtc = lastUsed
            };
        }

        internal static void AddAudit(ApplicationDbContext context, ClaimsPrincipal user, Device device, string action, string result, object metadata)
        {
            context.AuditLog.Add(new AuditLog
            {
                TenantId = device.TenantId,
                CustomerId = device.CustomerId,
                UserId = user.FindFirstValue(ClaimTypes.NameIdentifier),
                UserName = user.Identity?.Name,
                ObjectID = device.Id,
                ObjectName = device.Name,
                ObjectType = ObjectType.Device,
                ActionName = action,
                ActionData = JsonObjectSerializer.Serialize(metadata),
                ActionResult = result,
                ActiveDateTime = DateTime.UtcNow
            });
        }

        private static string[] RsaCertificatePaths(MqttBrokerSetting broker) =>
            [broker.CACertificateFile, broker.CAPrivateKeyFile, broker.CertificateFile, broker.PrivateKeyFile];

        private static string[] Sm2CertificatePaths(MqttBrokerSetting broker) =>
            [broker.Sm2CACertificateFile, broker.Sm2CAPrivateKeyFile];

        private static bool IsMissing(string[] paths) => paths.All(path => !CertificateFile.Exists(path) && !Directory.Exists(path));

        private static X509Certificate2? LoadPublicCertificate(string path)
        {
            try
            {
                return CertificateFile.Exists(path) ? X509Certificate2.CreateFromPem(CertificateFile.ReadAllText(path)) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return null;
            }
        }

        private static bool HasValidRsaCertificates(MqttBrokerSetting broker, string? host = null)
        {
            using var authority = X509Certificate2.CreateFromPemFile(broker.CACertificateFile, broker.CAPrivateKeyFile);
            using var server = X509Certificate2.CreateFromPemFile(broker.CertificateFile, broker.PrivateKeyFile);
            return authority.HasPrivateKey && server.HasPrivateKey
                && (host == null || server.MatchesHostname(host, allowWildcards: false, allowCommonName: false))
                && authority.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority);
        }

        private static bool HasValidSm2Authority(MqttBrokerSetting broker)
        {
            var authority = Sm2CertificateFactory.TryLoadAuthority(broker.Sm2CACertificateFile, broker.Sm2CAPrivateKeyFile);
            using var certificate = authority?.Certificate;
            return authority != null;
        }

        private static ApiResult InitializeCertificateFiles(Uri uri, string[] rsaPaths, string[] sm2Paths, ILogger logger)
        {
            var staging = Directory.CreateTempSubdirectory("iotsharp-ca-");
            var writtenPaths = new List<string>(6);
            try
            {
                var files = new List<(string Source, string Destination)>(6);
                if (rsaPaths.Length > 0)
                {
                    var caPath = Path.Combine(staging.FullName, "root-rsa.crt");
                    var caKey = Path.Combine(staging.FullName, "root-rsa.key");
                    var serverPath = Path.Combine(staging.FullName, "broker-rsa.crt");
                    var serverKey = Path.Combine(staging.FullName, "broker-rsa.key");
                    using var authority = uri.CreateCA(caPath, caKey);
                    var alternativeNames = new SubjectAlternativeNameBuilder();
                    if (IPAddress.TryParse(uri.Host, out var address))
                    {
                        alternativeNames.AddIpAddress(address);
                    }
                    else
                    {
                        alternativeNames.AddDnsName(uri.IdnHost);
                    }
                    using var server = authority.CreateTlsClientRSA($"CN={uri.IdnHost},O=IoTSharp", alternativeNames);
                    server.SavePem(serverPath, serverKey);
                    files.AddRange(new[] { caPath, caKey, serverPath, serverKey }.Zip(rsaPaths));
                }
                if (sm2Paths.Length > 0)
                {
                    var caPath = Path.Combine(staging.FullName, "root-sm2.crt");
                    var caKey = Path.Combine(staging.FullName, "root-sm2.key");
                    using var certificate = Sm2CertificateFactory.CreateRoot($"CN={uri.IdnHost},O=IoTSharp,OU=SM2-Device-CA", caPath, caKey);
                    files.AddRange(new[] { caPath, caKey }.Zip(sm2Paths));
                }
                foreach (var (source, destination) in files)
                {
                    var fullPath = Path.GetFullPath(destination);
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    using var input = CertificateFile.OpenRead(source);
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }
                    using var output = new FileStream(fullPath, options);
                    writtenPaths.Add(fullPath);
                    input.CopyTo(output);
                }
                return new ApiResult(ApiCode.Success, "内部 CA 文件已生成，MQTT 监听器将在服务重启后加载");
            }
            catch
            {
                foreach (var path in writtenPaths)
                {
                    try { CertificateFile.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "无法回收本次写入的证书文件 {Path}", path);
                    }
                }
                throw;
            }
            finally
            {
                try
                {
                    foreach (var path in new[] { "root-rsa.crt", "root-rsa.key", "broker-rsa.crt", "broker-rsa.key", "root-sm2.crt", "root-sm2.key" })
                    {
                        CertificateFile.Delete(Path.Combine(staging.FullName, path));
                    }
                    staging.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "无法清理临时证书目录 {Directory}", staging.FullName);
                }
            }
        }
    }

    public sealed class CertificateQueryDto
    {
        public int Offset { get; set; }
        public int Limit { get; set; } = 20;
        [MaxLength(32)] public string? Status { get; set; }
        [MaxLength(32)] public string? Profile { get; set; }
        [MaxLength(256)] public string? Search { get; set; }
    }

    public sealed class CertificateTlsEnableRequest
    {
        [Required, MaxLength(253)] public string Domain { get; set; }
    }

    public sealed class CertificateTlsSettingsDto
    {
        public bool Enabled { get; set; }
        public string Domain { get; set; }
        public bool RestartRequired { get; set; }
    }

    public sealed record CertificateTargetDto(Guid DeviceId, string DeviceName, string DeviceType,
        string TenantName, string CustomerName, string? Fingerprint);

    public sealed class CertificateIssueRequest
    {
        public string Profile { get; set; } = "x509-rsa";
        [MaxLength(128)] public string? ExpectedFingerprint { get; set; }
    }

    public sealed class CertificateRevokeRequest
    {
        [MaxLength(256)] public string? Reason { get; set; }
        [Required, MaxLength(128)] public string ExpectedFingerprint { get; set; }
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
        public bool CanInitialize { get; set; }
        public bool CanEnable { get; set; }
        public bool RestartRequired { get; set; }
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
        public string SerialNumber { get; set; }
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
        public string? DeviceName { get; set; }
        public string? Fingerprint { get; set; }
        public string? Profile { get; set; }
        public DateTime UsedAtUtc { get; set; }
        public string? Result { get; set; }
    }
}
