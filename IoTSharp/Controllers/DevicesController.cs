using IoTSharp.EventBus;
using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Controllers.Models;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Dtos;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Gateways;
using IoTSharp.Models;
using IoTSharp.Storage;
using IoTSharp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;
using MQTTnet.Server;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using System.Xml;
using Dic = System.Collections.Generic.Dictionary<string, string>;
using DicKV = System.Collections.Generic.KeyValuePair<string, string>;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using IoTSharp.Extensions.X509;
using AutoMapper;
using MQTTnet;

namespace IoTSharp.Controllers
{
    /// <summary>
    /// 设备管理
    /// </summary>
    [Route("api/[controller]")]
    [Authorize]
    [ApiController]
    public class DevicesController : ControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly MqttClientOptions _mqtt;
        private readonly UserManager<IdentityUser> _userManager;
        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly ILogger _logger;
        private readonly IStorage _storage;
        private readonly MqttServer _serverEx;
        private readonly AppSettings _setting;
        private readonly IPublisher _queue;
        private readonly FlowRuleProcessor _flowRuleProcessor;
        private readonly IEasyCachingProvider _caching;
        private readonly IServiceScopeFactory _scopeFactor;
        private readonly ILoggerFactory _loggerFactory;

        public DevicesController(UserManager<IdentityUser> userManager,
            SignInManager<IdentityUser> signInManager, ILogger<DevicesController> logger, MqttServer serverEx, ApplicationDbContext context, MqttClientOptions mqtt, IStorage storage, IOptions<AppSettings> options, IPublisher queue
            , IEasyCachingProviderFactory factory, FlowRuleProcessor flowRuleProcessor, IServiceScopeFactory scopeFactor, ILoggerFactory loggerFactory)
        {
            string _hc_Caching = $"{nameof(CachingUseIn)}-{Enum.GetName(options.Value.CachingUseIn)}";
            _context = context;
            _mqtt = mqtt;
            _userManager = userManager;
            _signInManager = signInManager;
            _logger = logger;
            _storage = storage;
            _serverEx = serverEx;
            _setting = options.Value;
            _queue = queue;
            _flowRuleProcessor = flowRuleProcessor;
            _caching = factory.GetCachingProvider(_hc_Caching);
            _scopeFactor = scopeFactor;
            _loggerFactory = loggerFactory;
        }

        /// <summary>
        /// 获取指定客户的设备列表
        /// </summary>
        /// <param name="customerId"></param>
        /// <returns></returns>
        // GET: api/Customers/All
        [HttpGet("Devices/Customers/All")]
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Guid>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<Device>>> GetAllDevices([FromQuery] Guid customerId)
        {
            var scope = DeviceUserScope.From(User);
            var scopedCustomerId = scope.SelectCustomer(customerId);
            var f = scope.Filter(_context).AsNoTracking().Where(c => c.CustomerId == scopedCustomerId);
            if (!f.Any())
            {
                return new ApiResult<List<Device>>(ApiCode.CustomerDoesNotHaveDevice, $"The customer {scopedCustomerId} does not have any device", null);
            }
            else
            {
                return new ApiResult<List<Device>>(ApiCode.Success, $"Successfully retrieved devices for customer {scopedCustomerId}", await f.ToListAsync());
            }
        }

        /// <summary>
        /// 获取指定客户的设备列表
        /// </summary>
        /// <returns></returns>
        // GET: api/Devices/Customers
        [HttpGet("Customers")]
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Guid>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<PagedData<DeviceDetailDto>>> GetDevices([FromQuery] DeviceParam m)
        {
            var scope = DeviceUserScope.From(User);
            m.Limit = m.Limit < 5 ? 5 : m.Limit;
            try
            {

                var scopedCustomerId = scope.SelectCustomer(m.customerId);
                var query = scope.Filter(_context).Where(c => c.CustomerId == scopedCustomerId);
                if (m.OnlyActive)
                {
                    var al = from a in _context.AttributeLatest
                             where a.Catalog == DataCatalog.AttributeLatest
                                 && a.KeyName == Constants._Active
                                 && a.Value_Boolean == true
                             select a.DeviceId;
                    query = from x in query where al.Contains(x.Id) select x;
                }
                if (m.OnlyConnected)
                {
                    var cl = from a in _context.AttributeLatest
                             where a.Catalog == DataCatalog.AttributeLatest
                                 && a.KeyName == Constants._Connected
                                 && a.Value_Boolean == true
                             select a.DeviceId;
                    query = from x in query where cl.Contains(x.Id) select x;
                }
                if (m.OnlyOnline)
                {
                    var utcNow = DateTime.UtcNow;
                    var cl = from a in _context.AttributeLatest
                             where a.Catalog == DataCatalog.AttributeLatest
                                 && a.KeyName == Constants._Connected
                                 && a.Value_Boolean == true
                             select a.DeviceId;
                    var connectionObserved = from a in _context.AttributeLatest
                                              where a.Catalog == DataCatalog.AttributeLatest
                                                  && (a.KeyName == Constants._LastConnectDateTime
                                                      || a.KeyName == Constants._LastDisconnectDateTime)
                                              select a.DeviceId;
                    var activeByRequest = from a in _context.AttributeLatest
                                          where a.Catalog == DataCatalog.AttributeLatest
                                              && a.KeyName == Constants._LastActivityDateTime
                                              && a.Value_DateTime.HasValue
                                              && !connectionObserved.Contains(a.DeviceId)
                                          join d in _context.Device on a.DeviceId equals d.Id
                                          where a.Value_DateTime.Value >= utcNow.AddSeconds(-d.Timeout)
                                          select a.DeviceId;
                    query = from x in query
                            where cl.Contains(x.Id) || activeByRequest.Contains(x.Id)
                            select x;
                }
                if (!string.IsNullOrEmpty(m.Name))
                {
                    if (Guid.TryParse(m.Name, out var id))
                    {
                        query = from x in query where x.Id == id select x;
                    }
                    else
                    {
                        query = from x in query where x.Name.Contains(m.Name) select x;
                    }
                }
                var total = await query.CountAsync();
                var devices = await query
                    .Include(c => c.DeviceIdentity)
                    .Include(c => c.Tenant)
                    .Include(c => c.Customer)
                    .Include(c => c.Owner)
                    .Include(c => c.Product)
                    .Include(c => c.Asset)
                    .Skip((m.Offset) * m.Limit)
                    .Take(m.Limit)
                    .ToListAsync();
                if (scope.CanManage)
                    await EnsureDeviceIdentitiesAsync(devices);
                var lst = devices.Select(x => ToDeviceDetailDto(x, scope.CanManage)).ToList();
                await QueryActivityInfo(lst);
                ApplyOnlineState(lst, DateTime.UtcNow);
                return new ApiResult<PagedData<DeviceDetailDto>>(ApiCode.Success, "OK", new PagedData<DeviceDetailDto>
                {
                    total = total,
                    rows = lst
                });
            }
            catch (Exception e)
            {
                return new ApiResult<PagedData<DeviceDetailDto>>(ApiCode.Exception, e.Message, null);
            }

        }
        private async Task QueryActivityInfo(DeviceDetailDto dev)
        {
            var id = dev.Id;
            var al = from a in _context.AttributeLatest
                     .AsNoTracking()
                     where id == a.DeviceId
                         && a.Catalog == DataCatalog.AttributeLatest
                         && (a.KeyName == Constants._Active
                             || a.KeyName == Constants._LastActivityDateTime
                             || a.KeyName == Constants._Connected
                             || a.KeyName == Constants._LastConnectDateTime
                             || a.KeyName == Constants._LastDisconnectDateTime)
                     select a;
            var alx = await al.ToListAsync();
            dev.StateObservedAtDateTime = alx.Count == 0 ? null : alx.Max(item => item.DateTime);
            if (alx != null)
            {
                alx.ForEach(a =>
                {
                    if (a.KeyName == Constants._Active)
                    {
                        dev.Active = (bool)a.Value_Boolean;
                        dev.ActiveObserved = true;
                    }
                    else if (a.KeyName == Constants._LastActivityDateTime)
                    {
                        dev.LastActivityDateTime = a.Value_DateTime;
                    }
                    else if (a.KeyName == Constants._Connected)
                    {
                        dev.Connected = a.Value_Boolean;
                    }
                    else if (a.KeyName == Constants._LastConnectDateTime)
                    {
                        dev.LastConnectDateTime = a.Value_DateTime;
                    }
                    else if (a.KeyName == Constants._LastDisconnectDateTime)
                    {
                        dev.LastDisconnectDateTime = a.Value_DateTime;
                    }
                });
            }
            ApplyOnlineState(new[] { dev }, DateTime.UtcNow);
        }
        private async Task QueryActivityInfo(List<DeviceDetailDto> lst)
        {
            if (lst.Count == 0)
            {
                return;
            }

            var devlst = lst.Select(c => c.Id).ToList();
            var al = from a in _context.AttributeLatest
                     .AsNoTracking()
                     where devlst.Contains(a.DeviceId)
                         && a.Catalog == DataCatalog.AttributeLatest
                         && (a.KeyName == Constants._Active
                             || a.KeyName == Constants._LastActivityDateTime
                             || a.KeyName == Constants._Connected
                             || a.KeyName == Constants._LastConnectDateTime
                             || a.KeyName == Constants._LastDisconnectDateTime)
                     select a;
            var allist = await al.ToListAsync();
            var devicesById = lst.ToDictionary(d => d.Id);
            allist.ForEach(a =>
            {
                if (devicesById.TryGetValue(a.DeviceId, out var dev))
                {
                    if (!dev.StateObservedAtDateTime.HasValue || a.DateTime > dev.StateObservedAtDateTime.Value)
                    {
                        dev.StateObservedAtDateTime = a.DateTime;
                    }
                    if (a.KeyName == Constants._Active)
                    {
                        dev.Active = (bool)a.Value_Boolean;
                        dev.ActiveObserved = true;
                    }
                    else if (a.KeyName == Constants._LastActivityDateTime)
                    {
                        dev.LastActivityDateTime = a.Value_DateTime;
                    }
                    else if (a.KeyName == Constants._Connected)
                    {
                        dev.Connected = a.Value_Boolean;
                    }
                    else if (a.KeyName == Constants._LastConnectDateTime)
                    {
                        dev.LastConnectDateTime = a.Value_DateTime;
                    }
                    else if (a.KeyName == Constants._LastDisconnectDateTime)
                    {
                        dev.LastDisconnectDateTime = a.Value_DateTime;
                    }
                }
            });
        }

        private static void ApplyOnlineState(IEnumerable<DeviceDetailDto> devices, DateTime utcNow)
        {
            foreach (var device in devices)
            {
                var state = DeviceOnlineState.Evaluate(
                    device.Active,
                    device.Connected,
                    device.LastActivityDateTime,
                    device.LastConnectDateTime,
                    device.LastDisconnectDateTime,
                    device.Timeout,
                    utcNow);
                device.Online = state.Online;
                device.OnlineReason = state.Reason;
                device.OnlineReasonText = state.Reason switch
                {
                    DeviceOnlineReason.PersistentConnection => "持久连接有效",
                    DeviceOnlineReason.RecentActivity => "最近活动在超时窗口内",
                    DeviceOnlineReason.Disconnected => "持久连接已断开",
                    DeviceOnlineReason.ActivityTimeout => "最近活动已超时",
                    _ => "缺少有效观测"
                };
                device.OnlineObservedAtDateTime = state.ObservedAtDateTime;
                ApplyDeviceState(device);
            }
        }

        private static void ApplyDeviceState(DeviceDetailDto device)
        {
            device.State = new DeviceStateDto
            {
                DeviceId = device.Id,
                ProductId = device.ProductId,
                AssetId = device.AssetId,
                ConnectionState = device.Connected switch
                {
                    true => DeviceConnectionState.Connected,
                    false => DeviceConnectionState.Disconnected,
                    _ => DeviceConnectionState.Unknown
                },
                ActivityState = device.ActiveObserved
                    ? device.Active ? DeviceActivityState.Active : DeviceActivityState.Inactive
                    : DeviceActivityState.Unknown,
                DataFreshness = DeviceDataFreshness.Unknown,
                FunctionalState = DeviceFunctionalState.Unknown,
                Online = device.Online,
                OnlineReason = device.OnlineReason,
                ObservedAt = ToUtcOffset(device.OnlineObservedAtDateTime),
                ReceivedAt = ToUtcOffset(device.StateObservedAtDateTime),
                Quality = IoTSharp.Contracts.Semantic.QualityStatus.Unknown
            };
        }

        private static DateTimeOffset? ToUtcOffset(DateTime? value)
        {
            return value.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc))
                : null;
        }

        private static DeviceDetailDto ToDeviceDetailDto(Device x, bool canManage)
        {
            return new DeviceDetailDto()
            {
                Id = x.Id,
                Name = x.Name,
                IdentityId = canManage ? x.DeviceIdentity?.IdentityId : null,
                IdentityValue = !canManage || x.DeviceIdentity?.IdentityType == IdentityType.X509Certificate
                    ? "" : x.DeviceIdentity?.IdentityValue,
                DeviceType = x.DeviceType,
                Owner = x.Owner == null ? null : new Gateway
                {
                    Id = x.Owner.Id, Name = x.Owner.Name, DeviceType = DeviceType.Gateway, Timeout = x.Owner.Timeout
                },
                OwnerName = x.Owner?.Name ?? x.Product?.Name,
                OwnerType = x.Owner != null ? nameof(DeviceType.Gateway) : x.Product != null ? "Product" : null,
                TenantId = x.Tenant.Id,
                TenantName = x.Tenant.Name,
                CustomerId = x.Customer.Id,
                CustomerName = x.Customer.Name,
                Timeout = x.Timeout,
                IdentityType = x.DeviceIdentity?.IdentityType ?? IdentityType.AccessToken,
                ProductId = x.Product?.Id,
                ProductName = x.Product?.Name,
                AssetId = x.Asset?.Id,
                AssetName = x.Asset?.Name,
                State = new DeviceStateDto
                {
                    DeviceId = x.Id,
                    ProductId = x.Product?.Id,
                    AssetId = x.Asset?.Id
                }
            };
        }

        private async Task<Product> FindDeviceProductAsync(Guid deviceId)
        {
            return await _context.Device
                .Where(d => d.Id == deviceId && d.Product != null && d.Product.Deleted == false)
                .Select(d => d.Product)
                .FirstOrDefaultAsync();
        }

        private async Task EnsureDeviceIdentityAsync(Device device, IdentityType? identityType = null, Product product = null)
        {
            product ??= await FindDeviceProductAsync(device.Id);
            var targetIdentityType = identityType
                ?? (product == null ? null : (IdentityType?)DeviceExtension.ResolveProductDefaultIdentityType(product))
                ?? device.DeviceIdentity?.IdentityType
                ?? IdentityType.AccessToken;
            if (targetIdentityType == IdentityType.ProductToken && product == null)
            {
                throw new InvalidOperationException("Product token authentication requires the device to belong to a product.");
            }

            _context.EnsureDeviceIdentity(device, targetIdentityType, product);
            await _context.SaveChangesAsync();
        }

        private async Task EnsureDeviceIdentitiesAsync(IList<Device> devices)
        {
            var missingDevices = devices.Where(d => d.DeviceIdentity == null).ToList();
            if (missingDevices.Count == 0)
            {
                return;
            }

            var deviceIds = missingDevices.Select(d => d.Id).ToList();
            var devicesWithProduct = await _context.Device
                .Include(d => d.Product)
                .Where(d => deviceIds.Contains(d.Id))
                .ToDictionaryAsync(d => d.Id);

            foreach (var device in missingDevices)
            {
                var product = devicesWithProduct.TryGetValue(device.Id, out var loaded)
                    ? loaded.Product
                    : null;
                _context.EnsureDeviceIdentity(device, DeviceExtension.ResolveProductDefaultIdentityType(product), product);
            }

            await _context.SaveChangesAsync();
        }

        /// <summary>
        /// 获取指定设备的认证方式信息
        /// </summary>
        /// <param name="deviceId"></param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpGet("{deviceId}/Identity")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<DeviceIdentity>> GetIdentity(Guid deviceId)
        {
            var dev = await FoundAsync(deviceId, manage: true);
            if (dev == null)
            {
                return new ApiResult<DeviceIdentity>(ApiCode.CantFindObject, "CantFindObject", null);
            }

            if (dev.DeviceIdentity == null)
            {
                await EnsureDeviceIdentityAsync(dev);
            }

            var did = dev.DeviceIdentity;
            if (did == null)
            {
                return new ApiResult<DeviceIdentity>(ApiCode.CantFindObject, "CantFindObject", null);
            }
            else if (did.IdentityType == IdentityType.X509Certificate)
            {
                return new ApiResult<DeviceIdentity>(ApiCode.Success, "OK", new DeviceIdentity() { Id = did.Id, IdentityType = did.IdentityType, IdentityId = did.IdentityId });
            }
            else
            {
                return new ApiResult<DeviceIdentity>(ApiCode.Success, "OK", did);
            }
        }

        /// <summary>
        /// 为当前用户可访问且未删除的设备生成 X509 认证信息，并保存新身份。
        /// </summary>
        /// <param name="deviceId">设备标识；沿用设备查询的租户和客户权限范围。</param>
        /// <returns>生成后的认证摘要，不返回私钥。</returns>
        [Authorize(Roles = nameof(UserRole.SystemAdmin))]
        [HttpGet("{deviceId}/CreateX509Identity")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<DeviceIdentity>> CreateX509Identity(Guid deviceId)
        {
            var option = _setting.MqttBroker;
            if (option.CACertificate == null)
            {
                return new ApiResult<DeviceIdentity>(ApiCode.ExceptionDeviceIdentity, "Not found CACertificate", null);
            }
            else
            {
                var dev = await FoundAsync(deviceId);
                if (dev != null)
                {
                    var did = dev.DeviceIdentity;
                    var previousCertificate = did?.IdentityType == IdentityType.X509Certificate && !string.IsNullOrWhiteSpace(did.IdentityValue)
                        ? CertificatesController.ToCertificateRow(did) : null;
                    try
                    {
                        var issued = DeviceCertificateIssuer.IssueX509(dev, option);
                        using (issued.Certificate)
                        {
                            did ??= _context.EnsureDeviceIdentity(dev, IdentityType.X509Certificate);
                            DeviceCertificateStore.SetIssuedCertificate(did, issued, "x509-rsa");
                        }
                        CertificatesController.AddAudit(_context, User, dev,
                            previousCertificate == null ? "IssueCertificate" : "ReissueCertificate", "已签发",
                            new { Certificate = CertificatesController.ToCertificateRow(did), PreviousCertificate = previousCertificate });
                        await _context.SaveChangesAsync();
                    }
                    catch (Exception exception)
                    {
                        return new ApiResult<DeviceIdentity>(ApiCode.ExceptionDeviceIdentity, exception.Message, null);
                    }
                    if (previousCertificate != null)
                    {
                        var mqtt = HttpContext.RequestServices?.GetService<MQTTService>();
                        if (mqtt != null)
                        {
                            await CertificatesController.DisconnectCertificateAsync(mqtt, _logger, previousCertificate.Fingerprint);
                        }
                    }
                    return new ApiResult<DeviceIdentity>(ApiCode.Success, "OK", new DeviceIdentity() { Id = did.Id, IdentityType = did.IdentityType, IdentityId = did.IdentityId });
                }
                else
                {
                    return new ApiResult<DeviceIdentity>(ApiCode.ExceptionDeviceIdentity, "Not found device identity", null);
                }
            }
        }


        /// <summary>
        /// 下载当前用户可访问且未删除设备的证书包，兼容新旧 JSON 证书字段大小写。
        /// </summary>
        /// <param name="deviceId">设备标识；沿用设备查询的租户和客户权限范围。</param>
        /// <returns>一个压缩包，包含ca.crt client.crt client.key</returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpGet("{deviceId}/DownloadCertificates")]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status200OK)]
        public async Task<ActionResult> DownloadCertificates(Guid deviceId)
        {
            try
            {
                var device = await FoundAsync(deviceId, manage: true);
                var dt = device?.DeviceIdentity;
                if (dt == null || dt.IdentityType != IdentityType.X509Certificate || string.IsNullOrEmpty(dt.IdentityValue))
                {
                    return Ok(new ApiResult(ApiCode.NotFoundDevice, "未找到设备或设备公钥、秘钥为空"));
                }
                DeviceCertificateStore.TryRead(dt.IdentityValue, out var certificateEnvelope);
                if (DeviceCertificateStore.IsRevoked(certificateEnvelope))
                {
                    return Ok(new ApiResult(ApiCode.ExceptionDeviceIdentity, "设备证书已经吊销，不能继续下载"));
                }
                else
                {
                    var tsl = JsonObjectSerializer.Deserialize<Dictionary<string, string>>(dt.IdentityValue);
                    if (tsl != null)
                    {
                        tsl = new Dictionary<string, string>(tsl, StringComparer.OrdinalIgnoreCase);
                    }
                    if (tsl == null
                        || !tsl.TryGetValue("PrivateKey", out var privateKey)
                        || !tsl.TryGetValue("PublicKey", out var publicKey)
                        || string.IsNullOrEmpty(privateKey)
                        || string.IsNullOrEmpty(publicKey))
                    {
                        return Ok(new ApiResult(ApiCode.NotFoundDevice, "秘钥格式未能解析。可能是版本不通。 "));
                    }
                    else
                    {
                        string fileNameZip = $"client_{dt.Device.Id.ToString().Replace("-", "")}.zip";
                        byte[] fileBytes = System.Text.Encoding.UTF8.GetBytes(publicKey);
                        byte[] fileBytes1 = System.Text.Encoding.UTF8.GetBytes(privateKey);
                        byte[] compressedBytes;
                        using (var outStream = new MemoryStream())
                        {
                            using (var archive = new ZipArchive(outStream, ZipArchiveMode.Create, true))
                            {
                                var fileInArchive = archive.CreateEntry("client.crt", CompressionLevel.Optimal);
                                using (var entryStream = fileInArchive.Open())
                                using (var fileToCompressStream = new MemoryStream(fileBytes))
                                {
                                    fileToCompressStream.CopyTo(entryStream);
                                }

                                var fileInArchive1 = archive.CreateEntry("client.key", CompressionLevel.Optimal);
                                using (var entryStream = fileInArchive1.Open())
                                using (var fileToCompressStream = new MemoryStream(fileBytes1))
                                {
                                    fileToCompressStream.CopyTo(entryStream);
                                }
                                var fileInArchive2 = archive.CreateEntry("ca.crt", CompressionLevel.Optimal);
                                var caFile = string.Equals(certificateEnvelope?.CertificateProfile, "sm2", StringComparison.OrdinalIgnoreCase)
                                    ? _setting.MqttBroker.Sm2CACertificateFile
                                    : _setting.MqttBroker.CACertificateFile;
                                using (var entryStream = fileInArchive2.Open())
                                using (var fileToCompressStream = new FileStream(caFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                                {
                                    fileToCompressStream.CopyTo(entryStream);
                                }
                            }
                            compressedBytes = outStream.ToArray();
                        }
                        return File(compressedBytes, "application/octet-stream", fileNameZip);
                    }
                }
            }
            catch (Exception ex)
            {
                return Ok(new ApiResult(ApiCode.NotFoundDevice, ex.Message));
            }
        }

        /// <summary>
        ///获取指定设备的最新属性
        /// </summary>
        /// <param name="deviceId"></param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/AttributeLatest")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<AttributeDataDto>>> GetAttributeLatest(Guid deviceId)
        {
            if (!await CanAccessDeviceAsync(deviceId))
            {
                return new ApiResult<List<AttributeDataDto>>(ApiCode.NotFoundDevice, "Device not found", null);
            }
            else
            {
                var latest = await _context.AttributeLatest
                    .AsNoTracking()
                    .Where(t => t.Catalog == DataCatalog.AttributeLatest && t.DeviceId == deviceId)
                    .ToListAsync();
                var devid = latest.Select(t => new AttributeDataDto
                {
                    DataSide = t.DataSide,
                    DateTime = t.DateTime,
                    KeyName = t.KeyName,
                    DataType = t.Type,
                    DeviceId = t.DeviceId,
                    Value = AttributeExposurePolicy.CanExposeValue(t.KeyName, includeSensitiveValues: false)
                        ? AttributeExposurePolicy.FilterValue(t.KeyName, t.ToObject())
                        : null
                }).ToList();
                return new ApiResult<List<AttributeDataDto>>(ApiCode.Success, "Ok", devid);
            }
        }

        /// <summary>
        ///获取指定Key和设备Id列表的最新属性
        /// </summary>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpPost("AttributeLatestByKeyNameAndDeviceId")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<AttributeDataDto>>> GetAttributeLatestByKeyNameAndDeviceId(AttributeLatestByKeyNameAndDeviceIdDto dto)
        {
            var accessible = DeviceUserScope.From(User).Filter(_context).Select(d => d.Id);
            var latest = await _context.AttributeLatest
                .Where(p => dto.deviceIds.Any(c => c == p.DeviceId)
                    && accessible.Contains(p.DeviceId)
                    && dto.keyNames.Contains(p.KeyName))
                .ToListAsync();
            var result = latest.Select(t => new AttributeDataDto
            {
                DeviceId = t.DeviceId,
                DataSide = t.DataSide,
                DateTime = t.DateTime,
                KeyName = t.KeyName,
                DataType = t.Type,
                Value = AttributeExposurePolicy.CanExposeValue(t.KeyName, includeSensitiveValues: false)
                    ? AttributeExposurePolicy.FilterValue(t.KeyName, t.ToObject())
                    : null
            }).ToList();
            return new ApiResult<List<AttributeDataDto>>(ApiCode.Success, "Ok", result);
        }



        /// <summary>
        /// 获取指定设备指定keys的最新属性
        /// </summary>
        /// <param name="deviceId">Which device do you read?</param>
        /// <param name="keys">Specify key name list , use , or space or  ; to split </param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/AttributeLatest/{keys}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<AttributeDataDto>>> GetAttributeLatest(Guid deviceId, string keys)
        {
            if (!await CanAccessDeviceAsync(deviceId))
            {
                return new ApiResult<List<AttributeDataDto>>(ApiCode.NotFoundDevice, "Device's  not found", null);
            }
            else
            {
                string[] keyarys = keys.Split(',', ' ', ';');
                var latest = await _context.AttributeLatest.AsNoTracking()
                    .Where(t => t.Catalog == DataCatalog.AttributeLatest
                        && t.DeviceId == deviceId
                        && keyarys.Contains(t.KeyName))
                    .ToListAsync();
                var result = latest.Select(t => new AttributeDataDto
                {
                    DataSide = t.DataSide,
                    DateTime = t.DateTime,
                    KeyName = t.KeyName,
                    DataType = t.Type,
                    Value = AttributeExposurePolicy.CanExposeValue(t.KeyName, includeSensitiveValues: false)
                        ? AttributeExposurePolicy.FilterValue(t.KeyName, t.ToObject())
                        : null
                }).ToList();
                return new ApiResult<List<AttributeDataDto>>(ApiCode.Success, "Ok", result);
            }
        }



        /// <summary>批量读取、单设备读取与写操作共享同一资源范围。</summary>
        private Task<bool> CanAccessDeviceAsync(Guid deviceId) =>
            DeviceUserScope.From(User).Filter(_context).AnyAsync(d => d.Id == deviceId);

        private Task<Device> FoundAsync(Guid deviceId, bool manage = false) =>
            DeviceUserScope.From(User).Filter(_context, manage)
                .Include(d => d.Tenant).Include(d => d.Customer).Include(d => d.DeviceIdentity)
                .Include(d => d.Owner).Include(d => d.Product).Include(d => d.Asset)
                .FirstOrDefaultAsync(d => d.Id == deviceId);





        /// <summary>
        ///获取指定设备的最新遥测数据
        /// </summary>
        /// <param name="deviceId"></param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/TelemetryLatest")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<TelemetryDataDto>>> GetTelemetryLatest(Guid deviceId)
        {
            if (!await CanAccessDeviceAsync(deviceId))
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }

            try
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Success, "Ok",
                    await _storage.GetTelemetryLatest(deviceId));
            }
            catch (Exception ex)
            {
                _logger.Log(LogLevel.Error, ex.Message);
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Exception, ex.Message,
                    null);
            }
        }

        /// <summary>
        /// 获取指定设备的指定key 的遥测数据
        /// </summary>
        /// <param name="deviceId">Which device do you read?</param>
        /// <param name="keys">指定键值列表， 使用分号或者逗号分割 。 </param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/TelemetryLatest/{keys}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<TelemetryDataDto>>> GetTelemetryLatest(Guid deviceId, string keys)
        {
            if (!await CanAccessDeviceAsync(deviceId))
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }
            else
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Success, "Ok", await _storage.GetTelemetryLatest(deviceId, keys));
            }
        }

        /// <summary>
        /// 获取指定设备和指定时间， 指定key的数据
        /// </summary>
        /// <param name="deviceId">Which device do you read?</param>
        /// <param name="keys">Specify key name list , use , or space or  ; to split </param>
        /// <param name="begin">开始以时间， 比如 2019-06-06 12:24</param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/TelemetryLatest/{keys}/{begin}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<TelemetryDataDto>>> GetTelemetryData(Guid deviceId, string keys, DateTime begin)
        {
            Device dev = await FoundAsync(deviceId);
            if (dev == null)
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }
            else
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Success, "Ok",
                    await _storage.LoadTelemetryAsync(deviceId, keys == "all" ? string.Empty : keys, begin, DateTime.UtcNow, TimeSpan.Zero, Aggregate.None));
            }
        }

        /// <summary>
        /// 返回指定设备的的遥测数据， 按照keyname 和指定时间范围获取，如果keyname 为 all  , 则返回全部key 的数据
        /// </summary>
        /// <param name="deviceId">Which device do you read?</param>
        /// <param name="keys">Specify key name list , use , or space or  ; to split </param>
        /// <param name="begin">For example: 2019-06-06 12:24</param>
        /// <param name="end">For example: 2019-06-06 12:24</param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{deviceId}/TelemetryData/{keys}/{begin}/{end}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<TelemetryDataDto>>> GetTelemetryData(Guid deviceId, string keys, DateTime begin, DateTime end)
        {
            Device dev = await FoundAsync(deviceId);
            if (dev == null)
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }
            else
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Success, "Ok",
                  await _storage.LoadTelemetryAsync(deviceId, keys == "all" ? string.Empty : keys, begin, end, TimeSpan.Zero, Aggregate.None));
            }
        }

        /// <summary>
        /// 返回指定设备的的遥测数据， 按照keyname 和指定时间范围获取，如果keyname 为 all  , 则返回全部key 的数据
        /// </summary>
        /// <param name="deviceId">指定设备ID</param>
        /// <param name="queryDto">查询条件例子:
        ///{
        /// "keys": "",
        /// "begin": "2022-03-23T11:44:56.488Z",
        /// "every": "1.03:14:56:166",
        /// "aggregate": "Mean"
        /// }
        /// </param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpPost("{deviceId}/TelemetryData")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<List<TelemetryDataDto>>> GetTelemetryData(Guid deviceId, TelemetryDataQueryDto queryDto)
        {
            Device dev = await FoundAsync(deviceId);
            if (dev == null)
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }
            else
            {
                return new ApiResult<List<TelemetryDataDto>>(ApiCode.Success, "Ok",
                         await _storage.LoadTelemetryAsync(deviceId, queryDto.keys, queryDto.begin, queryDto.end, queryDto.every, queryDto.aggregate));
            }
        }

        /// <summary>
        /// 获取设备详情
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        // GET: api/Devices/5
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("{id}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Guid>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<DeviceDetailDto>> GetDevice(Guid id)
        {
            Device x = await FoundAsync(id);
            if (x == null)
            {
                return new ApiResult<DeviceDetailDto>(ApiCode.ExceptionDeviceIdentity, "Device's Identity not found", null);
            }
            else
            {
                var scope = DeviceUserScope.From(User);
                if (scope.CanManage && x.DeviceIdentity == null)
                    await EnsureDeviceIdentityAsync(x);
                var device = ToDeviceDetailDto(x, scope.CanManage);
                await QueryActivityInfo(device);
                return new ApiResult<DeviceDetailDto>(ApiCode.Success, "Ok", device);
            }
        }

        /// <summary>
        /// 修改设备
        /// </summary>
        /// <param name="id"></param>
        /// <param name="device"></param>
        /// <returns></returns>
        // PUT: api/Devices/5
        [Authorize(Roles = nameof(UserRole.CustomerAdmin))]
        [HttpPut("{id}")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResult<Guid>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        [ProducesResponseType(StatusCodes.Status200OK)]
        public async Task<ApiResult<bool>> PutDevice(Guid id, DevicePutDto device)
        {
            if (device is null)
            {
                return new ApiResult<bool>(ApiCode.InValidData, "device payload is required", false);
            }

            if (id != device.Id)
            {
                return new ApiResult<bool>(ApiCode.InValidData, "Device's Identity not InValidData", false);
            }

            var dev = await FoundAsync(device.Id, manage: true);
            if (dev == null)
                return new ApiResult<bool>(ApiCode.NotFoundDevice, "Device not found", false);
            dev.Name = device.Name;
            dev.Timeout = device.Timeout;
            dev.DeviceType = device.DeviceType;
            try
            {
                Asset asset = null;
                if (device.AssetId.HasValue)
                {
                    asset = await _context.Assets.SingleOrDefaultAsync(item =>
                        item.Id == device.AssetId.Value
                        && item.Tenant.Id == dev.TenantId
                        && item.Customer.Id == dev.CustomerId
                        && !item.Deleted);
                    if (asset == null)
                    {
                        return new ApiResult<bool>(ApiCode.CantFindObject, "Asset not found in the current tenant and customer", false);
                    }
                }
                dev.Asset = asset;

                Product product = null;
                if (device.ProductId.HasValue)
                {
                    product = await _context.Products
                        .Include(p => p.Tenant)
                        .Include(p => p.Customer)
                        .SingleOrDefaultAsync(p => p.Id == device.ProductId.Value
                            && !p.Deleted
                            && p.Tenant.Id == dev.TenantId
                            && p.Customer.Id == dev.CustomerId);
                    if (product == null)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundProduct, "Product not found in the current tenant and customer", false);
                    }

                    dev.Product = product;
                }
                else
                {
                    product = await FindDeviceProductAsync(dev.Id);
                }
                if (device.IdentityType == IdentityType.ProductToken && product == null)
                {
                    return new ApiResult<bool>(ApiCode.InValidData, "Product token authentication requires the device to belong to a product", false);
                }

                _context.EnsureDeviceIdentity(dev, device.IdentityType, product);
                await _context.SaveChangesAsync();
                return new ApiResult<bool>(ApiCode.Success, "Ok", true);
            }
            catch (DbUpdateConcurrencyException)
            {
                if (!DeviceExists(id))
                {
                    //  return NotFound(new ApiResult<Guid>(ApiCode.NotFoundDevice, $"Device {id} not found ", id));

                    return new ApiResult<bool>(ApiCode.NotFoundDevice, "Device {id} not found ", false);
                }
                else
                {
                    throw;
                }
            }
        }



        [Authorize(Roles = nameof(UserRole.CustomerAdmin))]
        [HttpPost("product/{id}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<DevicePostDto>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<Device>> PostDevice(Guid id, DevicePostProductDto device)
        {
            var profile = DeviceUserScope.From(User);
            if (!profile.CanManage)
                return new ApiResult<Device>(ApiCode.DoNotAllow, "Access denied", null);
            var product = await _context.Products.Include(p => p.DefaultAttributes)
                .FirstOrDefaultAsync(p => p.Id == id
                    && !p.Deleted
                    && p.Tenant.Id == profile.Tenant
                    && p.Customer.Id == profile.Customer);
            if (product == null)
            {
                return new ApiResult<Device>(ApiCode.NotFoundProduct, "Not found Product", null);
            }
            var dto = new DevicePostDto() { ProductId = id, Name = device.Name, DeviceType = product.DefaultDeviceType, IdentityType = DeviceExtension.ResolveProductDefaultIdentityType(product), Timeout = product.DefaultTimeout };
            var dev = await PostDevice(dto);
            if (dev.Code == (int)ApiCode.Success)
            {
                return new ApiResult<Device>(ApiCode.Success, "Ok", dev.Data);
            }
            else
            {
                return dev;
            }
        }
        /// <summary>
        /// 创建设备， 客户ID和租户ID均为当前登录用户所属
        /// </summary>
        /// <param name="device"></param>
        /// <returns></returns>
        // POST: api/Devices
        [Authorize(Roles = nameof(UserRole.CustomerAdmin))]
        [HttpPost]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<DevicePostDto>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<Device>> PostDevice(DevicePostDto device)
        {
            var scope = DeviceUserScope.From(User);
            var customer = scope.CanManage
                ? await _context.Customer.Include(c => c.Tenant).SingleOrDefaultAsync(c =>
                    c.Id == scope.Customer && !c.Deleted && c.Tenant.Id == scope.Tenant && !c.Tenant.Deleted)
                : null;
            if (customer == null)
                return new ApiResult<Device>(ApiCode.NotFoundTenantOrCustomer, "Not found Tenant or Customer", null);

            Device devvalue = device.DeviceType == DeviceType.Gateway ? new Gateway() : new Device();
            devvalue.Name = device.Name;
            devvalue.DeviceType = device.DeviceType;
            devvalue.Timeout = device.Timeout;
            devvalue.Tenant = customer.Tenant;
            devvalue.Customer = customer;
            Asset asset = null;
            if (device.AssetId.HasValue)
            {
                asset = await _context.Assets.SingleOrDefaultAsync(item =>
                    item.Id == device.AssetId.Value
                    && item.Tenant.Id == customer.Tenant.Id
                    && item.Customer.Id == customer.Id
                    && !item.Deleted);
                if (asset == null)
                {
                    return new ApiResult<Device>(ApiCode.CantFindObject, "Asset not found in the current tenant and customer", null);
                }
                devvalue.Asset = asset;
            }

            Product product = null;
            if (device.ProductId.HasValue && device.ProductId.Value != Guid.Empty)
            {
                product = await _context.Products
                    .Include(p => p.Tenant)
                    .Include(p => p.Customer)
                    .FirstOrDefaultAsync(p => p.Id == device.ProductId.Value
                        && !p.Deleted
                        && p.Tenant.Id == devvalue.Tenant.Id
                        && p.Customer.Id == devvalue.Customer.Id);
                if (product == null)
                {
                    return new ApiResult<Device>(ApiCode.NotFoundProduct, "Not found Product", null);
                }
                devvalue.Product = product;
            }
            else if (device.IdentityType == IdentityType.ProductToken)
            {
                return new ApiResult<Device>(ApiCode.InValidData, "Product token authentication requires a product", null);
            }

            _context.Device.Add(devvalue);
            _context.AfterCreateDevice(devvalue, device.ProductId);
            _context.EnsureDeviceIdentity(devvalue, device.IdentityType, product);
            await _context.SaveChangesAsync();
            var deviceId = devvalue.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopeFactor.CreateScope();
                    var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
                    await publisher.PublishCreateDevice(deviceId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Publish create device event failed. DeviceId={DeviceId}", deviceId);
                }
            });
            return new ApiResult<Device>(ApiCode.Success, "Ok", devvalue);
        }

        /// <summary>
        /// 删除设备
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin))]
        [HttpDelete("{id}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Guid>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<bool>> DeleteDevice(Guid id)
        {
            Device device = await FoundAsync(id, manage: true);

            if (device == null)
            {
                return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer, "Device {id} not found", false);
            }

            try
            {
                if (device.DeviceType == DeviceType.Device)
                {
                    if (device.AssetId.HasValue)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer,
                            "Please remove the current device from its bound asset before deletion", false);
                    }

                    var assets = await _context.Assets.Where(c => c.OwnedAssets.Any(d => d.DeviceId == device.Id) && c.Deleted == false)
                        .ToListAsync();

                    if (assets.Count > 0)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer,
                            "Please remove the current device from the following known assets " +
                            assets.Aggregate("", (x, y) => x + "," + y.Name), false);
                    }

                    var cert = _context.DeviceIdentities.Include(d => d.Device).FirstOrDefault(c => c.Device.Id == device.Id);
                    if (cert != null)
                    {
                        _context.DeviceIdentities.RemoveRange(cert);
                        await _context.SaveChangesAsync();
                    }

                    var attrs = await _context.DataStorage.Where(c => c.DeviceId == device.Id).ToArrayAsync();
                    if (attrs.Length > 0)
                    {
                        _context.DataStorage.RemoveRange(attrs);
                        await _context.SaveChangesAsync();
                    }

                    var devicerules = await _context.DeviceRules.Where(c => c.Device.Id == device.Id).ToArrayAsync();

                    if (devicerules.Length > 0)
                    {
                        _context.DeviceRules.RemoveRange(devicerules);
                        await _context.SaveChangesAsync();
                    }
                    _context.Device.Remove(device);
                    await _context.SaveChangesAsync();
                    return new ApiResult<bool>(ApiCode.Success, "Ok", true);
                }

                if (device.DeviceType == DeviceType.Gateway)
                {
                    if (device.AssetId.HasValue)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer,
                            "Please remove the current gateway from its bound asset before deletion", false);
                    }

                    var devices = await _context.Device.Where(c => c.Owner.Id == device.Id).ToArrayAsync();
                    if (devices.Length > 0)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer,
                            "Please remove the following devices from the current gateway: " +
                            devices.Aggregate("", (x, y) => x + "," + y.Name), false);
                    }
                    var assets = await _context.Assets.Where(c => c.OwnedAssets.Any(d => d.DeviceId == device.Id) && c.Deleted == false)
                        .ToArrayAsync();

                    if (assets.Length > 0)
                    {
                        return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer,
                            "Please remove the current gateway from the following known assets " +
                            assets.Aggregate("", (x, y) => x + "," + y.Name), false);
                    }

                    var cert = _context.DeviceIdentities.Include(c => c.Device).FirstOrDefault(c => c.Device.Id == device.Id);
                    if (cert != null)
                    {
                        _context.DeviceIdentities.RemoveRange(cert);
                        await _context.SaveChangesAsync();
                    }

                    var attrs = await _context.DataStorage.Where(c => c.DeviceId == device.Id).ToArrayAsync();
                    if (attrs.Length > 0)
                    {
                        _context.DataStorage.RemoveRange(attrs);
                        await _context.SaveChangesAsync();
                    }
                    var devicerules = await _context.DeviceRules.Where(c => c.Device.Id == device.Id).ToArrayAsync();
                    if (devicerules.Length > 0)
                    {
                        _context.DeviceRules.RemoveRange(devicerules);
                        await _context.SaveChangesAsync();
                    }
                    _context.Device.Remove(device);
                    await _context.SaveChangesAsync();
                    return new ApiResult<bool>(ApiCode.Success, "Ok", true);
                }
            }
            catch (Exception ex)
            {
                return new ApiResult<bool>(ApiCode.Exception, ex.Message, false);
            }
            return new ApiResult<bool>(ApiCode.NotFoundTenantOrCustomer, "Device or Gateway {id} not found", false);
        }

        private bool DeviceExists(Guid id)
        {
            return _context.Device.Any(e => e.Id == id);
        }

        /// <summary>兼容原令牌路由。令牌只定位目标，必须另有管理权限并通过设备归属校验。</summary>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpPost("{access_token}/Rpc/{method}")]
        public async Task<ActionResult<string>> Rpc(string access_token, string method, int timeout, object args)
        {
            var target = await _context.Device.ResolveAccessTokenAsync(access_token, HttpContext.RequestAborted);
            return await InvokeCommandAsync(target?.Id ?? Guid.Empty, method, timeout, args);
        }

        /// <summary>按设备 ID 下发命令，调用方使用登录凭据，无需在 URL 中暴露设备密钥。</summary>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpPost("{deviceId:guid}/commands/{method}")]
        public Task<ActionResult<string>> Command(Guid deviceId, string method, int timeout, object args) =>
            InvokeCommandAsync(deviceId, method, timeout, args);

        private async Task<ActionResult<string>> InvokeCommandAsync(Guid deviceId, string method, int timeout, object args)
        {
            var target = await DeviceUserScope.From(User).Filter(_context, manage: true)
                .AsNoTracking().Include(d => d.Owner).SingleOrDefaultAsync(d => d.Id == deviceId, HttpContext.RequestAborted);
            if (target == null)
                return Ok(new ApiResult<Dic>(ApiCode.NotFoundDevice, "Device not found", null));
            if (!MqttTopicAuthorization.IsSegment(method) || timeout is < 0 or > 120)
                return BadRequest(new ApiResult(ApiCode.InValidData, "Invalid method or timeout"));

            var duration = TimeSpan.FromSeconds(timeout == 0 ? 10 : timeout);
            var payload = JsonObjectSerializer.Serialize(args);
            try
            {
                byte[] response;
                var host = _setting.MqttClient?.MqttBroker;
                if (string.IsNullOrEmpty(host) || host == "built-in")
                {
                    var broker = HttpContext.RequestServices.GetRequiredService<MqttBrokerAuthorization>();
                    response = await broker.InvokeAsync(target, method, payload, duration, HttpContext.RequestAborted);
                }
                else
                {
                    // 外部 Broker 保留原协议。名称不能唯一标识子设备时禁止向公共主题下发。
                    var name = target.Owner == null ? target.Id.ToString("D") : target.Name;
                    if (!MqttTopicAuthorization.IsSegment(name) || (target.Owner != null &&
                        (Guid.TryParse(name, out _) || name == "me" ||
                         await _context.Device.AnyAsync(d => d.Id != target.Id && d.Name == name && !d.Deleted))))
                        return BadRequest(new ApiResult(ApiCode.InValidData, "Ambiguous RPC target"));
                    using var client = new RpcClient(_mqtt, _logger);
                    await client.ConnectAsync();
                    try
                    {
                        response = await client.ExecuteAsync(duration, name, method, payload,
                            MqttQualityOfServiceLevel.AtMostOnce, HttpContext.RequestAborted);
                    }
                    finally
                    {
                        await client.DisconnectAsync();
                    }
                }
                return Ok(System.Text.Encoding.UTF8.GetString(response));
            }
            catch (MqttCommunicationTimedOutException)
            {
                return Ok(new ApiResult(ApiCode.RPCTimeout, "RPC timed out"));
            }
            catch (Exception ex)
            {
                _logger.LogWarning("RPC failed. DeviceId={DeviceId}, ErrorType={ErrorType}", target.Id, ex.GetType().Name);
                return Ok(new ApiResult(ApiCode.RPCFailed, "RPC failed"));
            }
        }

        /// <summary>
        /// 上传设备遥测。发布方确认接收后才返回成功，存储与规则处理仍由消费者完成。
        /// </summary>
        /// <param name="access_token">设备访问令牌。</param>
        /// <param name="telemetrys">设备上报的测点和值。</param>
        /// <returns>设备验证或入队结果。无法确认入队时返回 503。</returns>
        [AllowAnonymous]
        [HttpPost("{access_token}/Telemetry")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Dic>), StatusCodes.Status404NotFound)]
        [ProducesResponseType(typeof(ApiResult<Dic>), StatusCodes.Status503ServiceUnavailable)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<ApiResult<Dic>>> Telemetry(string access_token, Dictionary<string, object> telemetrys)
        {
            var (notFound, device) = _context.GetDeviceByToken(access_token);
            if (notFound)
            {
                return Ok(new ApiResult<Dic>(ApiCode.NotFoundDevice, "device access token not found", null));
            }

            if (!await TryPublishDeviceReportAsync(device.Id, DataCatalog.TelemetryData, telemetrys))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new ApiResult<Dic>(ApiCode.Exception, "Telemetry enqueue unconfirmed. Verify receipt before retrying.", null));
            }
            return Ok(new ApiResult<Dic>(ApiCode.Success, "OK", null));
        }

        /// <summary>
        /// 获取服务侧的设备属性
        /// </summary>
        /// <param name="access_token">Device 's access token </param>
        ///<param name="dataSide">Specifying data side.</param>
        ///<param name="keys">Specifying Attribute's keys</param>
        /// <returns></returns>
        [AllowAnonymous]
        [HttpGet("{access_token}/Attributes/{dataSide}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ApiResult<Dic>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<AttributeLatest>> Attributes(string access_token, DataSide dataSide, string keys)
        {
            Dic exceptions = new Dic();
            var (ok, device) = _context.GetDeviceByToken(access_token);
            if (ok)
            {
                return Ok(new ApiResult<Dic>(ApiCode.NotFoundDevice, "device access token not found", null));
            }
            else
            {
                var deviceId = device.Id;
                try
                {
                    var attributes = from dev in _context.AttributeLatest where dev.DeviceId == deviceId select dev;
                    var requestedKeys = keys.Split(',', options: StringSplitOptions.RemoveEmptyEntries);
                    var fs = (await attributes.AsNoTracking().ToListAsync())
                        .Where(at => at.DataSide == dataSide
                            && requestedKeys.Contains(at.KeyName)
                            && AttributeExposurePolicy.CanExposeValue(at.KeyName, includeSensitiveValues: false))
                        .Select(at => SanitizeAttribute(at))
                        .ToArray();
                    return Ok(new ApiResult<AttributeLatest[]>(ApiCode.Success, "Ok", fs));
                }
                catch (Exception ex)
                {
                    return Ok(new ApiResult(ApiCode.Exception, $"{deviceId}  {ex.Message}"));
                }
            }
        }

        /// <summary>复制设备属性并过滤 JSON/XML 中可能携带的连接凭据。</summary>
        /// <param name="attribute">待返回的属性。</param>
        /// <returns>经过默认凭据策略过滤后的属性副本。</returns>
        private static AttributeLatest SanitizeAttribute(AttributeLatest attribute)
        {
            var result = new AttributeLatest
            {
                Catalog = attribute.Catalog,
                DeviceId = attribute.DeviceId,
                KeyName = attribute.KeyName,
                DateTime = attribute.DateTime,
                DataSide = attribute.DataSide,
                Type = attribute.Type,
                Value_Boolean = attribute.Value_Boolean,
                Value_String = attribute.Value_String,
                Value_Long = attribute.Value_Long,
                Value_DateTime = attribute.Value_DateTime,
                Value_Double = attribute.Value_Double,
                Value_Json = attribute.Value_Json,
                Value_XML = attribute.Value_XML,
                Value_Binary = attribute.Value_Binary
            };

            if (AttributeExposurePolicy.CanExposeValue(attribute.KeyName, includeSensitiveValues: false))
            {
                if (attribute.Type == IoTSharp.Contracts.DataType.String)
                {
                    result.Value_String = AttributeExposurePolicy.FilterValue(attribute.KeyName, attribute.Value_String) as string;
                }
                else if (attribute.Type == IoTSharp.Contracts.DataType.Json)
                {
                    result.Value_Json = AttributeExposurePolicy.FilterValue(attribute.KeyName, attribute.Value_Json) as string;
                }
                else if (attribute.Type == IoTSharp.Contracts.DataType.XML)
                {
                    result.Value_XML = AttributeExposurePolicy.FilterValue(attribute.KeyName, attribute.Value_XML) as string;
                }
            }

            return result;
        }

        /// <summary>
        /// 上传设备客户端属性并等待发布方确认接收。
        /// </summary>
        /// <param name="access_token">设备访问令牌。</param>
        /// <param name="attributes">设备上报的属性和值。</param>
        /// <returns>设备验证或入队结果。无法确认入队时返回 503。</returns>
        [AllowAnonymous]
        [HttpPost("{access_token}/Attributes")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status503ServiceUnavailable)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<ApiResult>> Attributes(string access_token, Dictionary<string, object> attributes)
        {
            var (notFound, device) = _context.GetDeviceByToken(access_token);
            if (notFound)
            {
                return Ok(new ApiResult(ApiCode.NotFoundDevice, "device access token not found"));
            }

            if (!await TryPublishDeviceReportAsync(device.Id, DataCatalog.AttributeData, attributes))
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new ApiResult(ApiCode.Exception, "Attribute enqueue unconfirmed. Verify receipt before retrying."));
            }
            return Ok(new ApiResult(ApiCode.Success, "OK"));
        }

        /// <summary>先确认设备数据入队。附属活动通知失败时保留数据回执，避免设备重复上报已接收的数据。</summary>
        private async Task<bool> TryPublishDeviceReportAsync(Guid deviceId, DataCatalog catalog, Dictionary<string, object> values)
        {
            var message = new PlayloadData { DeviceId = deviceId, MsgBody = values, DataSide = DataSide.ClientSide, DataCatalog = catalog };
            try
            {
                if (catalog == DataCatalog.TelemetryData)
                    await _queue.PublishTelemetryData(message);
                else
                    await _queue.PublishAttributeData(message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("设备上报入队未确认。DeviceId={DeviceId}, Catalog={Catalog}, Error={Error}",
                    deviceId, catalog, ex.GetType().Name);
                return false;
            }

            try
            {
                await _queue.PublishActive(deviceId, ActivityStatus.Activity);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("设备上报已入队，活动通知未确认。DeviceId={DeviceId}, Catalog={Catalog}, Error={Error}",
                    deviceId, catalog, ex.GetType().Name);
            }
            return true;
        }

        /// <summary>
        /// 为网关的子设备或者普通设备上传告警信息
        /// </summary>
        /// <param name="access_token">token</param>
        /// <param name="alarm">警告内容</param>
        /// <returns></returns>
        /// <remarks>直连设备只代表自己。网关仅能指定已绑定且租户和客户一致的子设备。</remarks>
        [AllowAnonymous]
        [HttpPost("{access_token}/Alarm")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult<Dic>), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<ApiResult>> Alarm(string access_token, DeviceAlarmDto alarm)
        {
            var device = await _context.Device.ResolveAccessTokenAsync(access_token, HttpContext.RequestAborted);
            if (device == null)
                return Ok(new ApiResult<Dic>(ApiCode.NotFoundDevice, "device access token not found", null));

            var target = device;
            var name = alarm.OriginatorName;
            if (!string.IsNullOrWhiteSpace(name) && name != device.Name && !MqttTopicAuthorization.IsSelf(device, name))
            {
                if (device.DeviceType != DeviceType.Gateway)
                    return Ok(new ApiResult(ApiCode.NotFoundDevice, "Device not found"));
                var byId = Guid.TryParse(name, out var id);
                var matches = await _context.Device.AsNoTracking().WithActiveOwnership()
                    .Where(d => d.Owner.Id == device.Id && d.DeviceType == DeviceType.Device
                        && d.TenantId == device.TenantId && d.CustomerId == device.CustomerId
                        && (byId ? d.Id == id : d.Name == name)).Take(2).ToListAsync(HttpContext.RequestAborted);
                if (matches.Count != 1 || (!byId && matches[0].Name != name))
                    return Ok(new ApiResult(ApiCode.NotFoundDevice, "Device not found"));
                target = matches[0];
            }

            await _queue.PublishActive(device.Id, ActivityStatus.Activity);
            await _queue.PublishDeviceAlarm(new CreateAlarmDto
            {
                AlarmDetail = alarm.AlarmDetail, AlarmType = alarm.AlarmType,
                SourceTenantId = target.TenantId.GetValueOrDefault(),
                SourceCustomerId = target.CustomerId.GetValueOrDefault(),
                OriginatorName = target.Id.ToString("D"),
                OriginatorType = target.DeviceType == DeviceType.Gateway ? OriginatorType.Gateway : OriginatorType.Device,
                Serverity = alarm.Serverity
            });
            return Ok(new ApiResult());
        }

        /// <summary>
        /// Http方式调用RawDataGateway网关上传原始Json或者xml并通过规则链进行解析。
        /// </summary>
        /// <param name="access_token">Device 's access token </param>
        /// <param name="format"></param>
        /// <returns></returns>
        /// <remarks>需要在body里面填充数据</remarks>
        [AllowAnonymous]
        [HttpPost("{access_token}/PushDataToMap/{format}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<ApiResult>> PushDataToMap(string access_token, [FromRoute] string format = "json")
        {
            var body = string.Empty;
            using (StreamReader reader = new StreamReader(Request.Body))
            {
                body = await reader.ReadToEndAsync();
            }
            var (ok, _dev) = _context.GetDeviceByToken(access_token);
            if (ok || _dev.DeviceType != DeviceType.Gateway)
            {
                return NotFound(new ApiResult(ApiCode.NotFoundDevice, "gateway access token not found"));
            }
            else
            {
                using var sc = _scopeFactor.CreateScope();
                var hg = sc.ServiceProvider.GetService<RawDataGateway>();
                var result = await hg.ExecuteAsync(_dev, format, body);
                return result.Code == (int)ApiCode.Success ? Ok(result) : BadRequest(result);
            }
        }

        /// <summary>
        /// 上传原始Json或者xml 通过规则链进行解析。
        /// </summary>
        /// <param name="access_token">Device 's access token </param>
        /// <param name="format">只支持json和 xml， XML会转换为 Json。</param>
        /// <returns></returns>
        /// <remarks>需要在body里面填充数据</remarks>
        [AllowAnonymous]
        [HttpPost("{access_token}/PushDataToRuleChains/{fromat}")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ActionResult<ApiResult>> PushDataToRuleChains(string access_token, string format = "json")
        {
            var body = string.Empty;
            using (StreamReader reader = new StreamReader(Request.Body))
            {
                body = await reader.ReadToEndAsync();
            }
            var (ok, _dev) = _context.GetDeviceByToken(access_token);
            if (ok)
            {
                return NotFound(new ApiResult(ApiCode.NotFoundDevice, "gateway access token not found"));
            }
            else
            {
                string json = body;
                if (format == "xml")
                {
                    XmlDocument doc = new XmlDocument();
                    doc.LoadXml(body);
                    json = XmlJsonConverter.SerializeXmlNode(doc);
                }
                var rules = await _caching.GetAsync($"ruleid_{_dev.Id}_raw", async () =>
                {
                    var guids = await _context.GerDeviceRulesIdList(_dev.Id, EventType.RAW);
                    return guids;
                }
             , TimeSpan.FromSeconds(_setting.RuleCachingExpiration));
                if (rules.HasValue)
                {
                    try
                    {
                        rules.Value.ToList().ForEach(async g =>
                        {
                            _logger.LogInformation("设备 {DeviceId} 通过规则链 {RuleId} 处理数据", _dev.Id, g);

                            var result = await _flowRuleProcessor.RunFlowRules(g, JsonObjectSerializer.DeserializeUntyped(json), _dev.Id, FlowRuleRunType.Normal, null);

                            //     _context.SaveFlowResult(_dev.Id,g, result);

                        });
                        return Ok(new ApiResult(ApiCode.Success, "OK"));
                    }
                    catch (Exception ex)
                    {
                        return BadRequest(new ApiResult(ApiCode.Exception, ex.Message));
                    }
                }
                else
                {
                    _logger.LogInformation("设备数据不符合规范，未找到相关规则链，设备 {DeviceId}", _dev.Id);
                    return BadRequest(new ApiResult(ApiCode.InValidData, $"{_dev}的数据不符合规范， 也无相关规则链处理。"));
                }
            }
        }

        /// <summary>
        /// 为当前用户可访问且未删除的设备新增属性定义，配置保留键应使用专用入口。
        /// </summary>
        /// <param name="access_token">保留现有路由参数；设备范围使用当前登录账号校验。</param>
        /// <param name="attribute">待新增的设备属性定义。</param>
        /// <returns>新增结果；不可访问设备和配置保留键均不会写入。</returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpPost("{access_token}/AddAttribute")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<bool>> AddAttribute(string access_token, DeviceAttributeDto attribute)
        {
            if (attribute is null || attribute.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(attribute.KeyName))
            {
                return new ApiResult<bool>(ApiCode.InValidData, "attribute payload is invalid", false);
            }

            if (await FoundAsync(attribute.DeviceId, manage: true) == null)
            {
                return new ApiResult<bool>(ApiCode.NotFoundDevice, "device not found", false);
            }

            if (IsReservedConfigurationAttribute(attribute.KeyName))
            {
                return new ApiResult<bool>(ApiCode.InValidData,
                    "采集配置保留属性请使用专用 CollectionConfig API 更新。", false);
            }

            if (_context.DataStorage.Any(c =>
                c.DeviceId == attribute.DeviceId && c.KeyName.ToLower() == attribute.KeyName.ToLower()))
            {
                return new ApiResult<bool>(ApiCode.AlreadyExists, "this field name is exist", false);
            }
            _context.AttributeLatest.Add(new AttributeLatest()
            {
                DataSide = attribute.DataSide,
                DeviceId = attribute.DeviceId,
                Type = attribute.DataType,
                DateTime = DateTime.UtcNow,
                KeyName = attribute.KeyName,
                Catalog = DataCatalog.AttributeLatest
            });
            await _context.SaveChangesAsync();
            return new ApiResult<bool>(ApiCode.Success, "Ok", true);
        }

        /// <summary>
        /// 修改设备属性；采集配置保留键必须通过专用配置入口更新。
        /// </summary>
        /// <param name="devid">待修改设备标识。</param>
        /// <param name="attributes">按服务器侧、客户端侧和任意侧分组的属性值。</param>
        /// <returns>保存结果；任一侧含配置保留键时拒绝整个请求，不写入任何属性。</returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpPost("{devid}/EditAttribute")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ApiResult), StatusCodes.Status404NotFound)]
        [ProducesDefaultResponseType]
        public async Task<ApiResult<Dic>> EditAttribute(Guid devid, DeviceAttrEditDto attributes)
        {
            if (devid == Guid.Empty || await FoundAsync(devid, manage: true) == null)
            {
                return new ApiResult<Dic>(ApiCode.NotFoundDevice, "device not found", null);
            }

            attributes ??= new DeviceAttrEditDto();
            attributes.anyside ??= new Dictionary<string, object>();
            attributes.serverside ??= new Dictionary<string, object>();
            attributes.clientside ??= new Dictionary<string, object>();

            if (attributes.serverside.Keys.Concat(attributes.clientside.Keys).Concat(attributes.anyside.Keys)
                .Any(IsReservedConfigurationAttribute))
            {
                return new ApiResult<Dic>(ApiCode.InValidData,
                    "采集配置保留属性请使用专用 CollectionConfig API 更新。", null);
            }

            var result = await _context.SaveAsync<AttributeLatest>(attributes.anyside, devid, DataSide.AnySide);
            var result1 = await _context.SaveAsync<AttributeLatest>(attributes.serverside, devid, DataSide.ServerSide);
            var result2 = await _context.SaveAsync<AttributeLatest>(attributes.clientside, devid, DataSide.ClientSide);
            //如果保存时数据为空，则也认为保存成功
            if ((!attributes.anyside.Any() || (attributes.anyside.Any() && result.ret > 0))
                && (!attributes.serverside.Any() || (attributes.serverside.Any() && result1.ret > 0))
                && (!attributes.clientside.Any() || (attributes.clientside.Any() && result2.ret > 0))
                )
            {
                return new ApiResult<Dic>(ApiCode.Success, "Ok", null);
            }
            if (result.ret == 0)
            {
                return new ApiResult<Dic>(ApiCode.AlreadyExists, "anyside attribute update failed", new Dic(result.exceptions?.Select(f => new DicKV(f.Key, f.Value.Message)) ?? Array.Empty<DicKV>()));
            }
            if (result1.ret == 0)
            {
                return new ApiResult<Dic>(ApiCode.AlreadyExists, "serverside attribute update failed", new Dic(result1.exceptions?.Select(f => new DicKV(f.Key, f.Value.Message)) ?? Array.Empty<DicKV>()));
            }
            if (result2.ret == 0)
            {
                return new ApiResult<Dic>(ApiCode.AlreadyExists, "clientside attribute update failed", new Dic(result2.exceptions?.Select(f => new DicKV(f.Key, f.Value.Message)) ?? Array.Empty<DicKV>()));
            }

            return new ApiResult<Dic>(ApiCode.InValidData, " attributes update failed", null);
        }

        /// <summary>
        /// 删除当前用户可访问且未删除设备的普通属性，配置保留键应使用专用入口。
        /// </summary>
        /// <param name="input">要删除的属性。</param>
        /// <returns>删除结果；不可访问设备和配置保留键均不会删除。</returns>
        [Authorize(Roles = nameof(UserRole.CustomerAdmin) + "," + nameof(UserRole.TenantAdmin))]
        [HttpDelete("[action]")]
        public async Task<ApiResult<bool>> RemoveAttribute(RemoveDeviceAttributeInput input)
        {
            if (input is null || input.DeviceId == Guid.Empty || string.IsNullOrWhiteSpace(input.KeyName))
            {
                return new ApiResult<bool>(ApiCode.InValidData, "attribute payload is invalid", false);
            }

            if (await FoundAsync(input.DeviceId, manage: true) == null)
            {
                return new ApiResult<bool>(ApiCode.NotFoundDevice, "device not found", false);
            }

            if (IsReservedConfigurationAttribute(input.KeyName))
            {
                return new ApiResult<bool>(ApiCode.InValidData,
                    "采集配置保留属性请使用专用 CollectionConfig API 更新。", false);
            }

            var attribute = await _context.DataStorage.FirstOrDefaultAsync(c => c.DeviceId == input.DeviceId && c.KeyName == input.KeyName && c.DataSide == input.DataSide);
            if (attribute != null)
            {
                _context.DataStorage.Remove(attribute);
                await _context.SaveChangesAsync();
                return new ApiResult<bool>(ApiCode.Success, "attribute has being removed", true);
            }
            else
            {
                return new ApiResult<bool>(ApiCode.CantFindObject, $"this attribute '{input.KeyName}' does not exist", false);
            }
        }

        /// <summary>
        /// 按不区分大小写的键名识别由专用采集配置入口管理的属性。
        /// </summary>
        /// <param name="key">请求中的属性键名。</param>
        /// <returns>是否属于采集配置保留键。</returns>
        private static bool IsReservedConfigurationAttribute(string key) =>
            string.Equals(key, Constants._EdgeCollectionConfig, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, Constants._EdgeCollectionConfigVersion, StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, Constants._EdgeCollectionConfigUpdatedAt, StringComparison.OrdinalIgnoreCase);

        /// <summary>仅返回可见设备的会话摘要，避免公开原始会话中的凭据和客户端自报的标识。</summary>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("SessionStatus")]
        public async Task<ApiResult<List<SessionSummary>>> GetSessionStatus()
        {
            var sessions = await _serverEx.GetSessionsAsync();
            var visible = await VisibleSessionsAsync(sessions);
            return new(ApiCode.Success, "OK", sessions.Where(visible.ContainsKey)
                .Select(s => new SessionSummary(visible[s], s.CreatedTimestamp, s.PendingApplicationMessagesCount)).ToList());
        }

        /// <summary>连接统计与会话统计使用相同设备范围，不暴露其他客户的网络地址。</summary>
        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("ClientStatus")]
        public async Task<ApiResult<List<ClientSummary>>> GetClientStatus()
        {
            var clients = await _serverEx.GetClientsAsync();
            var visible = await VisibleSessionsAsync(clients.Select(c => c.Session));
            return new(ApiCode.Success, "OK", clients.Where(c => visible.ContainsKey(c.Session))
                .Select(c => new ClientSummary(visible[c.Session], c.ConnectedTimestamp, c.BytesReceived, c.BytesSent)).ToList());
        }

        [Authorize(Roles = nameof(UserRole.NormalUser))]
        [HttpGet("SessionsCount")]
        public async Task<ApiResult<int>> GetSessionsCount()
        {
            var clients = await _serverEx.GetClientsAsync();
            var visible = await VisibleSessionsAsync(clients.Select(c => c.Session));
            return new(ApiCode.Success, "OK", visible.Count);
        }

        private async Task<Dictionary<MqttSessionStatus, Guid>> VisibleSessionsAsync(IEnumerable<MqttSessionStatus> sessions)
        {
            var active = sessions.Where(s => s?.Items[nameof(Device)] is Device)
                .Select(s => (Session: s, Device: (Device)s.Items[nameof(Device)])).ToList();
            var ids = active.Select(item => item.Device.Id).Distinct().ToArray();
            var visible = await DeviceUserScope.From(User).Filter(_context)
                .Where(d => ids.Contains(d.Id)).Select(d => new { d.Id, d.TenantId, d.CustomerId })
                .ToDictionaryAsync(d => d.Id);
            return active.Where(item => visible.TryGetValue(item.Device.Id, out var row)
                    && row.TenantId == item.Device.TenantId && row.CustomerId == item.Device.CustomerId)
                .ToDictionary(item => item.Session, item => item.Device.Id);
        }

        public sealed record SessionSummary(Guid DeviceId, DateTime CreatedTimestamp, long PendingApplicationMessagesCount);
        public sealed record ClientSummary(Guid DeviceId, DateTime ConnectedTimestamp, long BytesReceived, long BytesSent);
    }
}
