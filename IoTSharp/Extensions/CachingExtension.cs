using EasyCaching.Core;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp.Extensions
{
    public static class CachingExtension
    {
        private static readonly TimeSpan KanbanCacheDuration = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan KanbanStaleCacheDuration = TimeSpan.FromHours(1);
        private static readonly TimeSpan KanbanQueryTimeout = TimeSpan.FromSeconds(8);

        public static HomeKanbanDto GetKanBanCache(this IEasyCachingProvider _caching, Guid tid, ApplicationDbContext _context)
        {


            var today = DateTime.Today.ToUniversalTime();
            var kbc = _caching.Get($"{nameof(HomeKanbanDto)}{tid}", () =>
            {
                HomeKanbanDto m = new();
                m.DeviceCount = _context.Device.Count(c => c.Tenant.Id == tid && !c.Deleted);
                m.EventCount = _context.BaseEvents.Count(c => c.Tenant.Id == tid && c.CreaterDateTime > today && c.EventStaus > -1);
                var online = _context.AttributeLatest
                    .Where(attribute => attribute.DataSide == DataSide.ServerSide
                        && attribute.KeyName == Constants._Active
                        && attribute.Value_Boolean == true
                        && _context.Device.Any(device => device.Id == attribute.DeviceId
                            && device.TenantId == tid && !device.Deleted))
                    .Select(attribute => new { attribute.DeviceId, attribute.DateTime })
                    .ToList();
                m.OnlineDeviceCount = online.Select(attribute => attribute.DeviceId).Distinct().Count();
                m.OnlineDeviceSnapshotUtc = online.Count == 0 ? null : online.Max(attribute => ToUtc(attribute.DateTime));
                m.OnlineDeviceCountSource = "database";
                m.OnlineDeviceCountFreshness = "fresh";
                m.OnlineDeviceCountReadAtUtc = DateTime.UtcNow;
                m.AttributesDataCount = null;
                m.AlarmsCount = _context.Alarms.Count(c => c.Tenant.Id == tid && c.StartDateTime > today);
                var tenantValue = tid.ToString();
                var tuc = from t in _context.UserClaims where t.ClaimType == IoTSharpClaimTypes.Tenant && t.ClaimValue == tenantValue select t;
                var uq = from u in _context.Users where tuc.Any(c => c.UserId == u.Id) select u;
                m.UserCount = uq.Count();
                m.ProductCount = _context.Products.Count(c => c.Tenant.Id == tid && !c.Deleted);
                m.RulesCount = _context.FlowRules.Count(c => c.Tenant.Id == tid && c.RuleStatus > -1);
                return m;
            }, KanbanCacheDuration);
            return kbc.Value;
        }

        /// <summary>读取指定租户或客户的看板统计，并仅在同一范围内回退到上一次快照。</summary>
        /// <param name="customerId">客户范围。为空时读取整个租户，供租户管理员和预热任务使用。</param>
        public static Task<HomeKanbanDto> GetKanBanCacheAsync(
            this IEasyCachingProvider _caching,
            Guid tid,
            ApplicationDbContext _context,
            CancellationToken cancellationToken = default,
            ILogger logger = null)
            => GetKanBanCacheAsync(_caching, tid, _context, cancellationToken, logger, customerId: null);

        public static async Task<HomeKanbanDto> GetKanBanCacheAsync(
            this IEasyCachingProvider _caching,
            Guid tid,
            ApplicationDbContext _context,
            CancellationToken cancellationToken,
            ILogger logger = null,
            Guid? customerId = null)
        {
            var allCustomers = !customerId.HasValue;
            var scopedCustomerId = customerId.GetValueOrDefault();
            var tenantCacheKey = $"{nameof(HomeKanbanDto)}{tid}";
            var cacheKey = allCustomers ? tenantCacheKey : $"{tenantCacheKey}:customer:{scopedCustomerId}";
            var staleCacheKey = $"{cacheKey}:stale";
            var cached = await _caching.GetAsync<HomeKanbanDto>(cacheKey, cancellationToken).ConfigureAwait(false);
            if (cached.HasValue)
            {
                var value = cached.Value;
                value.OnlineDeviceCountSource = value.OnlineDeviceCount.HasValue ? "cache" : "unknown";
                value.OnlineDeviceCountFreshness = GetOnlineSnapshotFreshness(
                    value.OnlineDeviceCountReadAtUtc,
                    DateTime.UtcNow);

                return value;
            }

            var stale = await _caching.GetAsync<HomeKanbanDto>(staleCacheKey, cancellationToken).ConfigureAwait(false);
            var fallback = stale.HasValue ? stale.Value : new HomeKanbanDto();
            var fallbackOnline = fallback.OnlineDeviceCount is { } fallbackCount
                ? new OnlineDeviceSnapshot(fallbackCount, fallback.OnlineDeviceSnapshotUtc, fallback.OnlineDeviceCountReadAtUtc)
                : (OnlineDeviceSnapshot?)null;
            var today = DateTime.Today.ToUniversalTime();
            var tenantValue = tid.ToString();
            var devices = _context.Device.Where(device => device.TenantId == tid && !device.Deleted
                && (allCustomers || device.CustomerId == scopedCustomerId));
            var allSucceeded = true;
            HomeKanbanDto m = new();

            var deviceCountResult = await ExecuteKanbanQueryAsync(
                "DeviceCount",
                token => devices.CountAsync(token),
                fallback.DeviceCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.DeviceCount = deviceCountResult.Value;
            allSucceeded &= deviceCountResult.Success;

            var onlineResult = await ExecuteKanbanQueryAsync<OnlineDeviceSnapshot?>(
                "OnlineDeviceCount",
                async token => await LoadOnlineDeviceSnapshotAsync(_context, devices, token).ConfigureAwait(false),
                fallbackOnline,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.OnlineDeviceCount = onlineResult.Value?.Count;
            m.OnlineDeviceSnapshotUtc = onlineResult.Value?.SnapshotUtc;
            m.OnlineDeviceCountReadAtUtc = onlineResult.Value?.ReadAtUtc ?? fallback.OnlineDeviceCountReadAtUtc;
            m.OnlineDeviceCountSource = onlineResult.Success ? "database" : fallbackOnline.HasValue ? "stale-cache" : "unknown";
            m.OnlineDeviceCountFreshness = onlineResult.Success
                ? "fresh"
                : fallbackOnline.HasValue
                    ? GetOnlineSnapshotFreshness(fallback.OnlineDeviceCountReadAtUtc, DateTime.UtcNow)
                    : "unknown";
            allSucceeded &= onlineResult.Success;

            var attributesResult = await ExecuteKanbanQueryAsync(
                "AttributesDataCount",
                async token => (int?)await _context.AttributeLatest.CountAsync(a =>
                    devices.Any(device => device.Id == a.DeviceId), token).ConfigureAwait(false),
                fallback.AttributesDataCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.AttributesDataCount = attributesResult.Value;
            allSucceeded &= attributesResult.Success;

            var eventResult = await ExecuteKanbanQueryAsync(
                "EventCount",
                token => _context.BaseEvents.CountAsync(c => c.Tenant.Id == tid && c.CreaterDateTime > today
                    && c.EventStaus > -1 && (allCustomers || c.Customer.Id == scopedCustomerId), token),
                fallback.EventCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.EventCount = eventResult.Value;
            allSucceeded &= eventResult.Success;

            var alarmsResult = await ExecuteKanbanQueryAsync(
                "AlarmsCount",
                token => allCustomers
                    ? _context.Alarms.CountAsync(c => c.Tenant.Id == tid && c.StartDateTime > today, token)
                    : _context.Alarms.CountAsync(c => c.Tenant.Id == tid && c.StartDateTime > today
                        && (c.Customer.Id == scopedCustomerId
                            || _context.Device.Any(device => device.Id == c.OriginatorId
                                && device.CustomerId == scopedCustomerId)), token),
                fallback.AlarmsCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.AlarmsCount = alarmsResult.Value;
            allSucceeded &= alarmsResult.Success;

            var userResult = await ExecuteKanbanQueryAsync(
                "UserCount",
                token =>
                {
                    if (allCustomers)
                    {
                        var tenantClaims = _context.UserClaims.Where(c =>
                            c.ClaimType == IoTSharpClaimTypes.Tenant && c.ClaimValue == tenantValue);
                        return _context.Users.CountAsync(u => tenantClaims.Any(c => c.UserId == u.Id), token);
                    }

                    return _context.Relationship
                        .Where(r => r.Tenant.Id == tid && r.Customer.Id == scopedCustomerId && r.IdentityUser != null)
                        .Select(r => r.IdentityUser.Id)
                        .Distinct()
                        .CountAsync(token);
                },
                fallback.UserCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.UserCount = userResult.Value;
            allSucceeded &= userResult.Success;

            var productResult = await ExecuteKanbanQueryAsync(
                "ProductCount",
                token => _context.Products.CountAsync(c => c.Tenant.Id == tid && !c.Deleted
                    && (allCustomers || c.Customer.Id == scopedCustomerId), token),
                fallback.ProductCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.ProductCount = productResult.Value;
            allSucceeded &= productResult.Success;

            var rulesResult = await ExecuteKanbanQueryAsync(
                "RulesCount",
                token => _context.FlowRules.CountAsync(c => c.Tenant.Id == tid && c.RuleStatus > -1
                    && (allCustomers || c.Customer.Id == scopedCustomerId), token),
                fallback.RulesCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.RulesCount = rulesResult.Value;
            allSucceeded &= rulesResult.Success;

            await _caching.SetAsync(cacheKey, m, KanbanCacheDuration, cancellationToken).ConfigureAwait(false);
            if (allSucceeded)
            {
                await _caching.SetAsync(staleCacheKey, m, KanbanStaleCacheDuration, cancellationToken).ConfigureAwait(false);
            }
            return m;
        }

        /// <summary>读取服务端活跃状态，并返回稳定设备去重后的数量和最新观测时间。</summary>
        private static async Task<OnlineDeviceSnapshot> LoadOnlineDeviceSnapshotAsync(
            ApplicationDbContext context,
            IQueryable<Device> devices,
            CancellationToken cancellationToken)
        {
            var deviceIds = devices.Where(device => !device.Deleted).Select(device => device.Id);
            var rows = await context.AttributeLatest
                .Where(attribute => attribute.DataSide == DataSide.ServerSide
                    && attribute.KeyName == Constants._Active
                    && attribute.Value_Boolean == true
                    && deviceIds.Contains(attribute.DeviceId))
                .Select(attribute => new { attribute.DeviceId, attribute.DateTime })
                .AsNoTracking()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var snapshotUtc = rows.Count == 0 ? (DateTime?)null : rows.Max(attribute => ToUtc(attribute.DateTime));
            return new OnlineDeviceSnapshot(rows.Select(attribute => attribute.DeviceId).Distinct().Count(), snapshotUtc, DateTime.UtcNow);
        }

        private static DateTime ToUtc(DateTime value)
            => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

        private readonly record struct OnlineDeviceSnapshot(int Count, DateTime? SnapshotUtc, DateTime? ReadAtUtc);

        /// <summary>
        /// 根据在线快照读取时间确定看板数据的新鲜度，避免把历史缓存继续标记为 fresh。
        /// </summary>
        /// <param name="readAtUtc">在线统计成功读取的 UTC 时间。</param>
        /// <param name="nowUtc">用于判定的当前 UTC 时间。</param>
        /// <returns>读取时间缺失或超过可用保留窗口时为 unknown。</returns>
        internal static string GetOnlineSnapshotFreshness(DateTime? readAtUtc, DateTime nowUtc)
        {
            if (!readAtUtc.HasValue)
            {
                return "unknown";
            }

            var age = NormalizeUtc(nowUtc) - NormalizeUtc(readAtUtc.Value);
            if (age < TimeSpan.Zero)
            {
                return "unknown";
            }

            return age <= KanbanCacheDuration
                ? "fresh"
                : age <= KanbanStaleCacheDuration
                    ? "stale"
                    : "unknown";
        }

        /// <summary>
        /// 将缓存序列化后丢失 Kind 标记的时间按平台 UTC 合同恢复。
        /// </summary>
        /// <param name="value">缓存中的时间值。</param>
        /// <returns>归一化后的 UTC 时间。</returns>
        private static DateTime NormalizeUtc(DateTime value)
        {
            return value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
        }

        private static async Task<(T Value, bool Success)> ExecuteKanbanQueryAsync<T>(
            string metric,
            Func<CancellationToken, Task<T>> query,
            T fallback,
            Guid tenantId,
            CancellationToken cancellationToken,
            ILogger logger)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(KanbanQueryTimeout);
            try
            {
                return (await query(timeoutSource.Token).ConfigureAwait(false), true);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning("刷新看板缓存统计超时，使用上一次缓存值。TenantId={TenantId}, Metric={Metric}, TimeoutSeconds={TimeoutSeconds}", tenantId, metric, KanbanQueryTimeout.TotalSeconds);
                return (fallback, false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "刷新看板缓存统计失败，使用上一次缓存值。TenantId={TenantId}, Metric={Metric}", tenantId, metric);
                return (fallback, false);
            }
        }
    }
}
