using IoTSharp.Contracts;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace IoTSharp.Data.Extensions
{
    public static class AlarmExtension
    {

        /// <summary>
        /// 根据来源名称或 GUID 查找所属设备、网关或资产并写入告警。
        /// </summary>
        /// <param name="_context">业务数据库上下文。</param>
        /// <param name="cad">设备上报的告警内容和来源。</param>
        /// <returns>写入结果，来源不存在时返回设备未找到。</returns>
        public static async Task<ApiResult<Alarm>> OccurredAlarm(this ApplicationDbContext _context, CreateAlarmDto cad)
            => await ResolveAlarmAsync(_context, cad, null, null);

        /// <summary>按已认证的用户归属解析来源。空声明不可退化为设备协议入口。</summary>
        public static Task<ApiResult<Alarm>> OccurredAlarm(this ApplicationDbContext context, CreateAlarmDto dto,
            Guid tenantId, Guid customerId)
        {
            if (tenantId == Guid.Empty || customerId == Guid.Empty)
                return Task.FromResult(new ApiResult<Alarm>(ApiCode.DoNotAllow, "告警归属无效。", null));
            return ResolveAlarmAsync(context, dto, tenantId, customerId);
        }

        private static async Task<ApiResult<Alarm>> ResolveAlarmAsync(ApplicationDbContext _context, CreateAlarmDto cad,
            Guid? tenantId, Guid? customerId)
        {
            if (string.IsNullOrWhiteSpace(cad?.OriginatorName))
                return new(ApiCode.InValidData, "告警来源不能为空。", null);
            Guid OriginatorId = Guid.Empty;
            Guid? sourceId = Guid.TryParse(cad.OriginatorName, out var parsedId) ? parsedId : null;
            OriginatorType originatorType = cad.OriginatorType;
            if (cad.OriginatorType == OriginatorType.Device || cad.OriginatorType == OriginatorType.Gateway || cad.OriginatorType == OriginatorType.Unknow)
            {
                // 设备协议入口传入已认证的 ID。禁止同名设备或把 GUID 当名称的设备截获该告警。
                IQueryable<Device> devices = _context.Device.WithActiveOwnership().Include(d => d.Tenant).Include(d => d.Customer);
                if (tenantId.HasValue)
                {
                    devices = devices.Where(d => d.TenantId == tenantId && d.CustomerId == customerId);
                    if (cad.OriginatorType == OriginatorType.Gateway)
                        devices = devices.Where(d => d.DeviceType == DeviceType.Gateway);
                    else if (cad.OriginatorType == OriginatorType.Device)
                        devices = devices.Where(d => d.DeviceType != DeviceType.Gateway);
                }
                var candidates = await devices.Where(d => sourceId.HasValue
                    ? d.Id == sourceId : d.Name == cad.OriginatorName).Take(2).ToListAsync();
                var dev = candidates.Count == 1 ? candidates[0] : null;
                if (dev != null)
                {
                    originatorType = dev.DeviceType == DeviceType.Gateway ? OriginatorType.Gateway : OriginatorType.Device;
                    OriginatorId = dev.Id;
                    return await _context.OccurredAlarm(cad, _alarm =>
                    {
                        _alarm.OriginatorType = originatorType;
                        _alarm.OriginatorId = OriginatorId;
                        _alarm.Tenant = dev.Tenant;
                        _alarm.Customer = dev.Customer;
                    });
                }
                else return new ApiResult<Alarm>(ApiCode.NotFoundDevice, "Originator name  not a device!", null);
            }
            else if (cad.OriginatorType == OriginatorType.Asset)
            {
                var assets = _context.Assets.Include(a => a.Tenant).Include(a => a.Customer)
                    .Where(a => !a.Deleted && !a.Tenant.Deleted && !a.Customer.Deleted && a.Customer.Tenant.Id == a.Tenant.Id);
                if (tenantId.HasValue)
                    assets = assets.Where(a => a.Tenant.Id == tenantId && a.Customer.Id == customerId);
                var candidates = await assets.Where(a => sourceId.HasValue
                    ? a.Id == sourceId : a.Name == cad.OriginatorName).Take(2).ToListAsync();
                var ass = candidates.Count == 1 ? candidates[0] : null;
                if (ass != null)
                {
                    originatorType = OriginatorType.Asset;
                    OriginatorId = ass.Id;
                    return await _context.OccurredAlarm(cad, _alarm =>
                    {
                        _alarm.OriginatorType = originatorType;
                        _alarm.OriginatorId = OriginatorId;
                        _alarm.Tenant = ass.Tenant;
                        _alarm.Customer = ass.Customer;
                    });
                }
                else return new ApiResult<Alarm>(ApiCode.NotFoundDevice, "Originator name not a asset", null);
            }
            else return new ApiResult<Alarm>(ApiCode.NotFoundDevice, "Originator name not a asset", null);
        }

        public static async Task<ApiResult<Alarm>> OccurredAlarm(this ApplicationDbContext _context, CreateAlarmDto dto, Action<Alarm> action)
        {
            var result = new ApiResult<Alarm>(ApiCode.InValidData, "", null);
            try
            {
                var alarm = new Alarm
                {
                    AckDateTime = DateTime.UtcNow,
                    AlarmDetail = dto.AlarmDetail,
                    AlarmStatus = AlarmStatus.Active_UnAck,
                    AlarmType = dto.AlarmType,
                    OriginatorType = dto.OriginatorType,
                    ClearDateTime = DateTime.UnixEpoch,
                    EndDateTime = DateTime.UnixEpoch,
                    Propagate = true,
                    Serverity = dto.Serverity,
                    StartDateTime = DateTime.UtcNow,
                };
                action?.Invoke(alarm);
                if (alarm.OriginatorId == Guid.Empty || alarm.Tenant == null || alarm.Customer == null
                    || alarm.Tenant.Id == Guid.Empty || alarm.Customer.Id == Guid.Empty)
                    return new(ApiCode.InValidData, "告警来源或归属无效。", null);
                var old = await _context.Alarms.FirstOrDefaultAsync(a =>
                    a.Tenant.Id == alarm.Tenant.Id && a.Customer.Id == alarm.Customer.Id
                    && a.OriginatorType == alarm.OriginatorType && a.OriginatorId == alarm.OriginatorId
                    && a.AlarmType == alarm.AlarmType
                    && (a.AlarmStatus == AlarmStatus.Cleared_UnAck || a.AlarmStatus == AlarmStatus.Active_UnAck));
                if (old != null)
                {
                    old.AlarmDetail = alarm.AlarmDetail;
                    if (old.Serverity != dto.Serverity && dto.Serverity != ServerityLevel.NoChange)
                    {
                        if (old.Serverity == ServerityLevel.Indeterminate && dto.Serverity != ServerityLevel.Indeterminate)
                        {
                            old.StartDateTime = DateTime.UtcNow;
                            alarm.Propagate = true;
                        }
                        else if (old.Serverity != ServerityLevel.Indeterminate && dto.Serverity == ServerityLevel.Indeterminate)
                        {
                            old.EndDateTime = DateTime.UtcNow;
                            if (old.ClearDateTime.Year == 1970)
                            {
                                old.ClearDateTime = DateTime.UtcNow;
                            }
                            alarm.Propagate = true;
                        }
                        else
                        {
                            alarm.Propagate = false;
                        }
                        old.Serverity = dto.Serverity;
                    }
                    alarm = old;
                }
                else
                {
                    alarm.Id = Guid.NewGuid();
                    _context.Alarms.Add(alarm);
                }
                int ret = await _context.SaveChangesAsync();
                result = new ApiResult<Alarm>(ret > 0 ? ApiCode.Success : ApiCode.NothingToDo, ret > 0 ? "OK" : "No data", alarm);
            }
            catch (DbUpdateException)
            {
                result = new ApiResult<Alarm>(ApiCode.Exception, "告警保存失败。", null);
            }
            return result;
        }
    }
}
