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
                m.OnlineDeviceCount = null;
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
                return cached.Value;
            }

            var stale = await _caching.GetAsync<HomeKanbanDto>(staleCacheKey, cancellationToken).ConfigureAwait(false);
            var fallback = stale.HasValue ? stale.Value : new HomeKanbanDto();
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

            var onlineResult = await ExecuteKanbanQueryAsync(
                "OnlineDeviceCount",
                async token => (int?)await _context.AttributeLatest.CountAsync(a => a.KeyName == Constants._Active
                    && a.Value_Boolean == true
                    && devices.Any(device => device.Id == a.DeviceId), token).ConfigureAwait(false),
                fallback.OnlineDeviceCount,
                tid,
                cancellationToken,
                logger).ConfigureAwait(false);
            m.OnlineDeviceCount = onlineResult.Value;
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
