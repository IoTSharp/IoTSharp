using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Extensions;
using IoTSharp.Dtos;
using IoTSharp.Models.FormFieldTypes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;
using System.Linq;

namespace IoTSharp.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    public class DynamicFormRemoteApiController : ControllerBase
    {
        private ApplicationDbContext _context;

        public DynamicFormRemoteApiController(ApplicationDbContext context)
        {
            this._context = context;
        }

        /// <summary>在调用者可见的有效设备内按名称筛选，只返回表单需要的标识及显示名。</summary>
        [HttpGet]
        public ApiResult<List<NzOption>> GetDeviceListForComboxDataSouce(string q)
        {
            var profile = this.GetUserProfile();
            var devices = _context.Device.WithActiveOwnership().Where(d => d.TenantId == profile.Tenant);
            if (!User.IsInRole(nameof(UserRole.TenantAdmin)) && !User.IsInRole(nameof(UserRole.SystemAdmin)))
                devices = devices.Where(d => d.CustomerId == profile.Customer);
            if (!string.IsNullOrWhiteSpace(q)) devices = devices.Where(d => d.Name.Contains(q));
            return new ApiResult<List<NzOption>>(ApiCode.Success, "Ok",
                devices.OrderBy(d => d.Name).ThenBy(d => d.Id).Take(10).Select(d => new { d.Id, d.Name }).ToList()
                    .Select(c => new NzOption { value = c.Id.ToString(), label = c.Name, title = c.Name }).ToList());
        }
    }
}