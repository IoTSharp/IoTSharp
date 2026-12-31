using IoTSharp.Contracts;
using IoTSharp.Controllers.Models;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Extensions;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Models;
using IoTSharp.Models.Rule;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ShardingCore.Extensions;
using InfluxDB.Client.Api.Domain;
using System.CodeDom.Compiler;
using Humanizer;

namespace IoTSharp.Controllers
{
    [Route("api/[controller]/[action]")]
    [Authorize]
    [ApiController]
    public class RulesController : ControllerBase
    {
        private ApplicationDbContext _context;
        private readonly FlowRuleProcessor _flowRuleProcessor;
        private readonly TaskExecutorHelper _helper;
        private UserManager<IdentityUser> _userManager;

        public RulesController(ApplicationDbContext context, UserManager<IdentityUser> userManager, FlowRuleProcessor flowRuleProcessor, TaskExecutorHelper helper)
        {
            this._userManager = userManager;
            this._context = context;
            _flowRuleProcessor = flowRuleProcessor;
            _helper = helper;
        }

        private bool CustomerScoped => !User.IsInRole(nameof(UserRole.TenantAdmin))
            && !User.IsInRole(nameof(UserRole.SystemAdmin));

        /// <summary>试运行、编辑和查询共用权限边界。租户管理员可以管理本租户的客户规则。</summary>
        private IQueryable<FlowRule> VisibleRules()
        {
            var profile = this.GetUserProfile();
            var query = _context.FlowRules.Where(r => r.Tenant.Id == profile.Tenant && !r.Tenant.Deleted
                && r.Customer.Tenant.Id == profile.Tenant && !r.Customer.Deleted && r.RuleStatus > -1);
            return CustomerScoped ? query.Where(r => r.Customer.Id == profile.Customer) : query;
        }

        /// <summary>节点必须同时属于已授权的规则及其当前有效版本。</summary>
        private Task<bool> HasNodeAsync(Guid ruleId, Guid flowId) => VisibleRules().AnyAsync(rule =>
            rule.RuleId == ruleId && _context.Flows.Any(node => node.FlowId == flowId && node.FlowStatus > 0
                && node.FlowRule.RuleId == rule.RuleId && node.Tenant.Id == rule.Tenant.Id
                && node.Customer.Id == rule.Customer.Id));

        private IQueryable<BaseEvent> VisibleEvents()
        {
            var visible = VisibleRules();
            return _context.BaseEvents.Where(e => e.EventStaus > -1 && e.Tenant.Id == e.FlowRule.Tenant.Id
                && e.Customer.Id == e.FlowRule.Customer.Id && visible.Any(rule => rule.RuleId == e.FlowRule.RuleId));
        }

        /// <summary>
        /// 更新节点的条件表达式
        /// </summary>
        /// <returns> </returns>
        ///

        [HttpPost]
        public async Task<ApiResult<bool>> UpdateFlowExpression(UpdateFlowExpression m)
        {
            var profile = this.GetUserProfile();
            var visible = VisibleRules();
            var flow = await _context.Flows.SingleOrDefaultAsync(c => c.FlowId == m.FlowId && c.Tenant.Id == profile.Tenant
                && c.FlowStatus > 0 && c.Customer.Id == c.FlowRule.Customer.Id
                && visible.Any(rule => rule.RuleId == c.FlowRule.RuleId));
            if (flow != null)
            {
                flow.Conditionexpression = m.Expression;
                _context.Flows.Update(flow);
                await _context.SaveChangesAsync();

                return new ApiResult<bool>(ApiCode.Success, "Ok", true);
            }
            return new ApiResult<bool>(ApiCode.InValidData, "can't find this object", false);
        }

        [HttpPost]
        public ApiResult<PagedData<FlowRule>> Index([FromBody] RulePageParam m)
        {
            var profile = this.GetUserProfile();

            Expression<Func<FlowRule, bool>> condition = x => x.RuleStatus > -1 && x.Tenant.Id == profile.Tenant;
            if (CustomerScoped)
                condition = condition.And(x => x.Customer.Id == profile.Customer);
            if (!string.IsNullOrEmpty(m.Name))
            {
                condition = condition.And(x => x.Name.Contains(m.Name));
            }

            if (m.CreatTime != null && m.CreatTime.Length == 2)
            {
                condition = condition.And(x => x.CreatTime > m.CreatTime[0] && x.CreatTime < m.CreatTime[1]);
            }

            if (!string.IsNullOrEmpty(m.Creator))
            {
                condition = condition.And(x => x.Creator == m.Creator);
            }

            return new ApiResult<PagedData<FlowRule>>(ApiCode.Success, "OK", new PagedData<FlowRule>
            {
                total = _context.FlowRules.Count(condition),
                rows = _context.FlowRules.OrderByDescending(c => c.CreatTime).Where(condition).Skip((m.Offset) * m.Limit).Take(m.Limit).ToList()
            });
        }

        [HttpPost]
        public async Task<ApiResult<bool>> Save(FlowRule m)
        {
            var profile = this.GetUserProfile();
            try
            {
                m.MountType = m.MountType;
                m.RuleStatus = 1;
                _context.JustFill(this, m);
                m.CreatTime = DateTime.UtcNow;
                _context.FlowRules.Add(m);
                await _context.SaveChangesAsync();
                return new ApiResult<bool>(ApiCode.Success, "OK", true);
            }
            catch (Exception ex)
            {
                return new ApiResult<bool>(ApiCode.Exception, ex.Message, false);
            }
        }

        [HttpPost]
        public async Task<ApiResult<bool>> Update(FlowRule m)
        {
            var profile = this.GetUserProfile();
            var flowrule = VisibleRules().SingleOrDefault(c => c.RuleId == m.RuleId);
            if (flowrule != null)
            {
                try
                {
                    flowrule.MountType = m.MountType;
                    flowrule.Name = m.Name;
                    flowrule.RuleDesc = m.RuleDesc;
                    _context.FlowRules.Update(flowrule);
                    await _context.SaveChangesAsync();
                    return new ApiResult<bool>(ApiCode.Success, "OK", true);
                }
                catch (Exception ex)
                {
                    return new ApiResult<bool>(ApiCode.Exception, ex.Message, false);
                }
            }
            return new ApiResult<bool>(ApiCode.Success, "can't find this object", false);
        }

        [HttpGet]
        public async Task<ApiResult<bool>> Delete(Guid id)
        {
            var profile = this.GetUserProfile();
            var rule = VisibleRules().SingleOrDefault(c => c.RuleId == id);
            if (rule != null)
            {
                try
                {
                    _context.FlowOperations.RemoveRange(_context.FlowOperations.Where(c => c.FlowRule.RuleId == id).ToList());
                    await _context.SaveChangesAsync();
                    _context.BaseEvents.RemoveRange(_context.BaseEvents.Where(c => c.FlowRule.RuleId == id).ToList());
                    await _context.SaveChangesAsync();
                    _context.Flows.RemoveRange(_context.Flows.Where(c => c.FlowRule.RuleId == id).ToList());
                    await _context.SaveChangesAsync();
                    _context.DeviceRules.RemoveRange(_context.DeviceRules.Where(c => c.FlowRule.RuleId == id).ToList());
                    await _context.SaveChangesAsync();
                    _context.FlowRules.Remove(rule);
                    await _context.SaveChangesAsync();
                    return new ApiResult<bool>(ApiCode.Success, "OK", true);
                }
                catch (Exception ex)
                {
                    return new ApiResult<bool>(ApiCode.Exception, ex.Message, false);
                }
            }

            return new ApiResult<bool>(ApiCode.Success, "can't find this object", false);
        }

        [HttpGet]
        public ApiResult<FlowRule> Get(Guid id)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var rule = _context.FlowRules.SingleOrDefault(c => c.RuleId == id && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer));
            if (rule != null)
            {
                return new ApiResult<FlowRule>(ApiCode.Success, "OK", rule);
            }

            return new ApiResult<FlowRule>(ApiCode.CantFindObject, "can't find this object", null);
        }

        /// <summary>
        /// 复制一个规则副本
        /// </summary>
        /// <param name="flowRule"></param>
        /// <returns></returns>

        [HttpPost]
        public async Task<ApiResult<bool>> Fork(FlowRule flowRule)
        {
            var profile = this.GetUserProfile();
            var rule = await VisibleRules().SingleOrDefaultAsync(c => c.RuleId == flowRule.RuleId);
            if (rule != null)
            {


                var _customer = await _context.Customer.SingleOrDefaultAsync(c => c.Id == profile.Customer);
                var _tenant = await _context.Tenant.SingleOrDefaultAsync(c => c.Id == profile.Tenant);
                var newrule = new FlowRule();
                newrule.DefinitionsXml = rule.DefinitionsXml;
                newrule.Describes = flowRule.Describes;
                //     newrule.Creator = profile.Id.ToString();
                newrule.Name = flowRule.Name;
                newrule.CreatTime = DateTime.UtcNow;
                newrule.ExecutableCode = rule.ExecutableCode;
                newrule.RuleDesc = flowRule.RuleDesc;
                newrule.RuleStatus = 1;
                newrule.MountType = rule.MountType;
                newrule.ParentRuleId = rule.RuleId;
                newrule.CreateId = new Guid();
                newrule.SubVersion = rule.SubVersion + 0.01;

                newrule.Customer = _customer;
                newrule.Tenant = _tenant;
                newrule.Creator = profile.Id.ToString();
                _context.FlowRules.Add(newrule);
                await _context.SaveChangesAsync();

                var flows = _context.Flows.Where(c => c.FlowRule.RuleId == rule.RuleId && c.CreateId == rule.CreateId
                    && c.Tenant.Id == profile.Tenant && c.Customer.Id == c.FlowRule.Customer.Id).ToList();
                var newflows = flows.Select(c => new Flow()
                {
                    FlowRule = newrule,
                    Conditionexpression = c.Conditionexpression,
                    CreateDate = DateTime.UtcNow,
                    FlowStatus = 1,
                    FlowType = c.FlowType,
                    Flowdesc = c.Flowdesc,
                    Incoming = c.Incoming,
                    Flowname = c.Flowname,
                    NodeProcessClass = c.NodeProcessClass,
                    NodeProcessMethod = c.NodeProcessMethod,
                    NodeProcessParams = c.NodeProcessParams,
                    NodeProcessScript = c.NodeProcessScript,
                    NodeProcessScriptType = c.NodeProcessScriptType,
                    NodeProcessType = c.NodeProcessType,
                    ObjectId = c.ObjectId,
                    Outgoing = c.Outgoing,
                    SourceId = c.SourceId,
                    TargetId = c.TargetId,
                    Customer = _customer,
                    Tenant = _tenant,
                    bpmnid = c.bpmnid,
                    CreateId = newrule.CreateId
                }).ToList();
                if (newflows.Count > 0)
                {
                    _context.Flows.AddRange(newflows);
                    await _context.SaveChangesAsync();
                }

                return new ApiResult<bool>(ApiCode.Success, "Ok", true);
            }
            else
            {
            }

            return new ApiResult<bool>(ApiCode.CantFindObject, "can't find this object", false);
        }

        [HttpPost]
        public ApiResult<bool> BindDevice(ModelRuleBind m)
        {
            var profile = this.GetUserProfile();
            if (m.dev != null)

            {
                foreach (var d in m.dev.ToList())
                {
                    if (!_context.DeviceRules.Any(c => c.FlowRule.RuleId == m.rule && c.Device.Id == d))
                    {
                        var scoped = CustomerScoped;
                        var dev = _context.Device.SingleOrDefault(c => c.Id == d && !c.Deleted && c.Tenant.Id == profile.Tenant
                            && (!scoped || c.CustomerId == profile.Customer));
                        var rule = VisibleRules().SingleOrDefault(c => c.RuleId == m.rule);
                        if (dev != null)
                        {
                            if (rule != null)
                            {
                                var dr = new DeviceRule();
                                dr.Device = dev;
                                dr.FlowRule = rule;
                                dr.ConfigDateTime = DateTime.UtcNow;
                                dr.ConfigUser = profile.Id;
                                _context.DeviceRules.Add(dr);
                            }
                            else
                            {
                                return new ApiResult<bool>(ApiCode.CantFindObject, "can not found that rule:" + m.rule, false);
                            }
                        }
                        else
                        {
                            return new ApiResult<bool>(ApiCode.CantFindObject, "can not found that device:" + d, false);
                        }
                    }
                }
                _context.SaveChanges();
                return new ApiResult<bool>(ApiCode.Success, "rule binding success", true);
            }

            return new ApiResult<bool>(ApiCode.CantFindObject, "No device found", false);
        }

        [HttpGet]
        public async Task<ApiResult<bool>> DeleteDeviceRules(Guid deviceId, Guid ruleId)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var map = await _context.DeviceRules.Include(c => c.Device)
                .Include(c => c.FlowRule).FirstOrDefaultAsync(c => c.FlowRule.RuleId == ruleId && c.Device.Id == deviceId
                    && c.Device.Tenant.Id == profile.Tenant && c.FlowRule.Tenant.Id == profile.Tenant
                    && (!scoped || (c.Device.CustomerId == profile.Customer && c.FlowRule.Customer.Id == profile.Customer)));
            if (map != null)
            {
                _context.DeviceRules.Remove(map);
                _context.SaveChanges();
                return new ApiResult<bool>(ApiCode.Success, "rule has been removed", true);
            }
            return new ApiResult<bool>(ApiCode.CantFindObject, "this mapping was not found", true);
        }

        [HttpGet]
        public ApiResult<List<FlowRule>> GetDeviceRules(Guid deviceId)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            return new ApiResult<List<FlowRule>>(ApiCode.Success, "Ok", _context.DeviceRules.Include(c => c.Device)
                .Where(c => c.Device.Id == deviceId && c.Device.Tenant.Id == profile.Tenant
                    && c.FlowRule.Tenant.Id == profile.Tenant
                    && (!scoped || (c.Device.CustomerId == profile.Customer && c.FlowRule.Customer.Id == profile.Customer)))
                .Select(c => c.FlowRule).Select(c => new FlowRule() { RuleId = c.RuleId, CreatTime = c.CreatTime, Name = c.Name, RuleDesc = c.RuleDesc }).ToList());
        }

        [HttpGet]
        public async Task<ApiResult<PagedData<DeviceRuleDto>>> GetRuleDevices([FromQuery] DeviceParam m)
        {


            var profile = this.GetUserProfile();
            var visible = VisibleRules();
            Expression<Func<DeviceRule, bool>> condition = x => x.Device.Customer.Id == profile.Customer && !x.Device.Deleted && x.Device.Tenant.Id == profile.Tenant
                && x.FlowRule.RuleId == m.ruleId && visible.Any(rule => rule.RuleId == x.FlowRule.RuleId);
            if (!string.IsNullOrEmpty(m.Name))
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(m.Name, @"(?im)^[{(]?[0-9A-F]{8}[-]?(?:[0-9A-F]{4}[-]?){3}[0-9A-F]{12}[)}]?$"))
                {
                    condition = condition.And(x => x.Device.Id == Guid.Parse(m.Name));
                }
                else
                {
                    condition = condition.And(x => x.Device.Name.Contains(m.Name));
                }

            }


            var rows = await _context.DeviceRules.Include(c => c.FlowRule).Include(c => c.Device).Where(condition)
                .Select(c => new DeviceRuleDto()
                {
                    Id = c.Device.Id,
                    DeviceType = c.Device.DeviceType,
                    EnableTrace = c.EnableTrace,
                    Name = c.Device.Name,
                    Timeout = c.Device.Timeout
                }).Skip(m.Offset * m.Limit).Take(m.Limit).ToListAsync();
            var total = await _context.DeviceRules.Include(c => c.FlowRule).Include(c => c.Device).Where(condition).Select(c => c.Device).CountAsync();
            return new ApiResult<PagedData<DeviceRuleDto>>(ApiCode.Success, "Ok", new PagedData<DeviceRuleDto> { rows = rows, total = total });
        }

        [HttpGet]
        public ApiResult<List<Flow>> GetFlows(Guid ruleId)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            return new ApiResult<List<Flow>>(ApiCode.Success, "Ok",
                _context.Flows.Include(c => c.FlowRule)
                .Where(c => c.FlowRule.RuleId == ruleId && c.FlowStatus > 0 && c.Tenant.Id == profile.Tenant
                    && (!scoped || c.Customer.Id == profile.Customer)).ToList());
        }

        /// <summary>
        /// 在当前租户和客户范围内保存规则图，并停用该规则的旧流程节点。
        /// </summary>
        [HttpPost]
        public ApiResult<bool> SaveDiagram(ModelWorkFlow m)
        {
            if (m is null || string.IsNullOrWhiteSpace(m.Biz))
            {
                return new ApiResult<bool>(ApiCode.InValidData, "workflow payload is invalid", false);
            }

            Activity activity;
            try
            {
                activity = JsonObjectSerializer.Deserialize<Activity>(m.Biz);
            }
            catch (JsonException ex)
            {
                return new ApiResult<bool>(ApiCode.InValidData, ex.Message, false);
            }

            if (activity is null || activity.RuleId == Guid.Empty)
            {
                return new ApiResult<bool>(ApiCode.InValidData, "workflow payload is invalid", false);
            }

            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var CreatorId = Guid.NewGuid();
            var CreateDate = DateTime.UtcNow;
            var rule = _context.FlowRules.Include(c => c.Customer).Include(c => c.Tenant).FirstOrDefault(c =>
                c.RuleId == activity.RuleId
                && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer));
            if (rule is null)
            {
                return new ApiResult<bool>(ApiCode.CantFindObject, "can't find that rule", false);
            }

            if (!User.IsInRole(nameof(UserRole.SystemAdmin)) &&
                (activity.BaseBpmnObjects?.Any(n => RuleScriptPolicy.RequiresApproval(n.BizObject?.flowscripttype)) == true
                 || activity.Tasks?.Any(n => RuleScriptPolicy.RequiresApproval(n.BizObject?.flowscripttype)) == true))
                return new(ApiCode.DoNotAllow, RuleScriptPolicy.Denied, false);

            rule.DefinitionsXml = m.Xml;
            rule.Creator = profile.Id.ToString();
            rule.CreateId = CreatorId;
            _context.Flows.Where(c => c.FlowRule.RuleId == rule.RuleId
                && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer)).ToList().ForEach(c =>
            {
                c.FlowStatus = -1;
            });
            _context.FlowRules.Update(rule);
            _context.SaveChanges();
            if (activity.BaseBpmnObjects != null)
            {
                var fw = activity.BaseBpmnObjects.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    NodeProcessScript = c.BizObject.flowscript,
                    NodeProcessScriptType = c.BizObject.flowscripttype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.StartEvents != null)
            {
                var fw = activity.StartEvents.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.EndEvents != null)
            {
                var fw = activity.EndEvents.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.SequenceFlows != null)
            {
                var fw = activity.SequenceFlows.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    SourceId = c.sourceId,
                    TargetId = c.targetId,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Conditionexpression = c.BizObject.conditionexpression,
                    NodeProcessParams = c.BizObject.NodeProcessParams,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.Tasks != null)
            {
                var fw = activity.Tasks.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    NodeProcessParams = c.BizObject.NodeProcessParams,
                    NodeProcessClass = c.BizObject.NodeProcessClass,
                    NodeProcessScript = c.BizObject.flowscript,
                    NodeProcessScriptType = c.BizObject.flowscripttype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant,
                    Flowdesc = JsonObjectSerializer.Serialize(c.BizObject.profile ?? new object())
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.DataInputAssociations != null)
            {
                var fw = activity.DataInputAssociations.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.DataOutputAssociations != null)
            {
                var fw = activity.DataOutputAssociations.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.TextAnnotations != null)
            {
                var fw = activity.TextAnnotations.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.Containers != null)
            {
                var fw = activity.Containers.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.GateWays != null)
            {
                _context.Flows.AddRange(activity.GateWays.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                }).ToList());
                _context.SaveChanges();
            }

            if (activity.DataStoreReferences != null)
            {
                var fw = activity.DataStoreReferences.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.Lane != null)
            {
                var fw = activity.Lane.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fw);
                _context.SaveChanges();
            }

            if (activity.LaneSet != null)
            {
                var fws = activity.LaneSet.Select(c => new Flow
                {
                    FlowRule = rule,
                    Flowname = c.BizObject.Flowname,
                    bpmnid = c.id,
                    FlowType = c.bpmntype,
                    FlowStatus = 1,
                    CreateId = CreatorId,
                    Createor = profile.Id,
                    CreateDate = CreateDate,
                    Customer = rule.Customer,
                    Tenant = rule.Tenant
                });

                _context.Flows.AddRange(fws);
                _context.SaveChanges();
            }
            return new ApiResult<bool>(ApiCode.Success, "Ok", true);
        }


        /// <summary>
        /// 在当前租户和客户范围内保存节点式规则图，并停用该规则的旧流程节点。
        /// </summary>
        [HttpPost]
        public ApiResult<bool> SaveDiagramV(ModelDiagram m)
        {
            if (m?.nodes == null || m.lines == null || m.RuleId == Guid.Empty || m.nodes.Any(n => n == null) || m.lines.Any(l => l == null))
            {
                return new ApiResult<bool>(ApiCode.InValidData, "diagram payload is invalid", false);
            }

            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            try
            {
                var CreatorId = Guid.NewGuid();
                var CreateDate = DateTime.UtcNow;
                var rule = _context.FlowRules.Include(c => c.Customer).Include(c => c.Tenant).FirstOrDefault(c =>
                    c.RuleId == m.RuleId
                    && c.Tenant.Id == profile.Tenant
                    && (!scoped || c.Customer.Id == profile.Customer));
                if (rule is null)
                {
                    return new ApiResult<bool>(ApiCode.CantFindObject, "can't find that rule", false);
                }

                if (!User.IsInRole(nameof(UserRole.SystemAdmin))
                    && m.nodes.Any(n => n.nodetype == "script" && RuleScriptPolicy.RequiresApproval(n.mata)))
                    return new(ApiCode.DoNotAllow, RuleScriptPolicy.Denied, false);

                rule.Creator = profile.Id.ToString();
                rule.CreateId = CreatorId;
                _context.Flows.Where(c => c.FlowRule.RuleId == rule.RuleId
                    && c.Tenant.Id == profile.Tenant
                    && (!scoped || c.Customer.Id == profile.Customer)).ToList().ForEach(c =>
                {
                    c.FlowStatus = -1;
                });
                _context.FlowRules.Update(rule);
                _context.SaveChanges();
                foreach (var item in m.nodes)
                {
                    switch (item.nodetype)
                    {

                        case "basic":
                            {

                                var node = new Flow
                                {
                                    FlowRule = rule,
                                    Flowname = item.name,
                                    bpmnid = item.nodeId,
                                    FlowType = item.nodenamespace,
                                    FlowStatus = 1,
                                    CreateId = CreatorId,
                                    Createor = profile.Id,
                                    CreateDate = CreateDate,
                                    Customer = rule.Customer,
                                    Tenant = rule.Tenant,

                                    FlowClass = item.nodeclass,
                                    FlowNameSpace = item.nodetype,
                                    FlowIcon = item.icon,
                                    Top = item.top,
                                    Left = item.left
                                };
                                _context.Flows.AddRange(node);
                                _context.SaveChanges();
                            }
                            break;
                        case "executor":
                            {
                                var node = new Flow
                                {
                                    FlowRule = rule,
                                    Flowname = item.name,
                                    bpmnid = item.nodeId,
                                    FlowType = item.nodenamespace,
                                    NodeProcessParams = item.content,
                                    NodeProcessScriptType = item.nodetype,

                                    NodeProcessClass = item.mata,
                                    FlowStatus = 1,
                                    CreateId = CreatorId,
                                    Createor = profile.Id,
                                    CreateDate = CreateDate,
                                    Customer = rule.Customer,
                                    Tenant = rule.Tenant,

                                    FlowClass = item.nodeclass,
                                    FlowNameSpace = item.nodetype,
                                    FlowIcon = item.icon,
                                    Top = item.top,
                                    Left = item.left
                                };
                                _context.Flows.AddRange(node);
                                _context.SaveChanges();
                            }
                            break;
                        case "script":
                            {
                                var node = new Flow
                                {
                                    FlowRule = rule,
                                    Flowname = item.name,
                                    bpmnid = item.nodeId,
                                    FlowType = item.nodenamespace,
                                    NodeProcessScript = item.content,
                                    NodeProcessScriptType = item.mata,
                                    FlowStatus = 1,
                                    CreateId = CreatorId,
                                    Createor = profile.Id,
                                    CreateDate = CreateDate,
                                    Customer = rule.Customer,
                                    Tenant = rule.Tenant,
                                    FlowClass = item.nodeclass,
                                    FlowNameSpace = item.nodetype,
                                    FlowIcon = item.icon,
                                    Top = item.top,
                                    Left = item.left
                                };
                                _context.Flows.AddRange(node);
                                _context.SaveChanges();
                            }
                            break;

                    }

                }


                foreach (var item in m.lines)
                {

                    var node = new Flow
                    {
                        FlowRule = rule,
                        Flowname = item.linename,
                        bpmnid = item.lineId,
                        FlowType = item.linenamespace,
                        TargetId = item.targetId,
                        SourceId = item.sourceId,
                        Conditionexpression = item.condition,
                        FlowNameSpace = "line",
                        FlowStatus = 1,
                        CreateId = CreatorId,
                        Createor = profile.Id,
                        CreateDate = CreateDate,
                        Customer = rule.Customer,
                        Tenant = rule.Tenant
                    };
                    _context.Flows.AddRange(node);
                    _context.SaveChanges();

                }

                return new ApiResult<bool>(ApiCode.Success, "Ok", true);

            }
            catch (Exception exception)
            {
                return new ApiResult<bool>(ApiCode.Exception, exception.Message, false);
            }

        }

        [HttpGet]
        public async Task<ApiResult<ModelDiagram>> GetDiagramV(Guid id)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;

            try
            {

                var flows = await _context.Flows
                    .Where(c => c.FlowRule.RuleId == id && c.FlowStatus > 0 && c.Tenant.Id == profile.Tenant
                        && (!scoped || c.Customer.Id == profile.Customer))
                    .ToListAsync();
                ModelDiagram m = new ModelDiagram();
                m.lines = new List<LineObject>();
                m.nodes = new List<NodeObject>();
                foreach (var item in flows)
                {
                    switch (item.FlowNameSpace)
                    {
                        case "line":
                            {
                                m.lines.Add(new LineObject()
                                {
                                    sourceId = item.SourceId,
                                    linename = item.Flowname,
                                    targetId = item.TargetId,
                                    condition = item.Conditionexpression,
                                    linenamespace = item.FlowType,
                                    lineId = item.bpmnid,
                                });
                            }
                            break;
                        case "basic":
                            {
                                m.nodes.Add(new NodeObject()
                                {

                                    nodeId = item.bpmnid,
                                    nodetype = item.FlowNameSpace,
                                    name = item.Flowname,
                                    nodeclass = item.FlowClass,
                                    nodenamespace = item.FlowType,
                                    icon = item.FlowIcon,
                                    top = item.Top,
                                    left = item.Left
                                });
                            }
                            break;
                        case "script":
                            {
                                m.nodes.Add(new NodeObject()
                                {

                                    nodeId = item.bpmnid,
                                    nodetype = item.FlowNameSpace,
                                    name = item.Flowname,
                                    content = item.NodeProcessScript,
                                    mata = item.NodeProcessScriptType,
                                    nodeclass = item.FlowClass,
                                    nodenamespace = item.FlowType,
                                    icon = item.FlowIcon,
                                    top = item.Top,
                                    left = item.Left
                                });
                            }
                            break;
                        case "executor":
                            {
                                m.nodes.Add(new NodeObject()
                                {

                                    nodeId = item.bpmnid,
                                    nodetype = item.FlowNameSpace,
                                    name = item.Flowname,
                                    content = item.NodeProcessParams,
                                    mata = item.NodeProcessClass,
                                    nodeclass = item.FlowClass,
                                    nodenamespace = item.FlowType,
                                    icon = item.FlowIcon,
                                    top = item.Top,
                                    left = item.Left

                                });
                            }
                            break;



                    }
                }

                return new ApiResult<ModelDiagram>(ApiCode.Success, "Ok", m);

            }
            catch (Exception exception)
            {
                return new ApiResult<ModelDiagram>(ApiCode.Exception, exception.Message, null);
            }


        }



        [HttpGet]
        public async Task<ApiResult<Activity>> GetDiagram(Guid id)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var ruleflow = await _context.FlowRules.FirstOrDefaultAsync(c => c.RuleId == id && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer));
            if (ruleflow is null)
            {
                return new ApiResult<Activity>(ApiCode.CantFindObject, "can't find that rule", null);
            }

            Activity activity = new Activity();

            activity.SequenceFlows ??= new List<SequenceFlow>();
            activity.GateWays ??= new List<GateWay>();
            activity.Tasks ??= new List<IoTSharp.Models.Rule.BaseTask>();
            activity.LaneSet ??= new List<BpmnBaseObject>();
            activity.EndEvents ??= new List<BpmnBaseObject>();
            activity.StartEvents ??= new List<BpmnBaseObject>();
            activity.Containers ??= new List<BpmnBaseObject>();
            activity.BaseBpmnObjects ??= new List<BpmnBaseObject>();
            activity.DataStoreReferences ??= new List<BpmnBaseObject>();
            activity.SubProcesses ??= new List<BpmnBaseObject>();
            activity.DataOutputAssociations ??= new List<BpmnBaseObject>();
            activity.DataInputAssociations ??= new List<BpmnBaseObject>();
            activity.Lane ??= new List<BpmnBaseObject>();
            activity.TextAnnotations ??= new List<BpmnBaseObject>();
            activity.RuleId = id;
            var flows = _context.Flows.Where(c => c.FlowRule.RuleId == id && c.FlowStatus > 0 && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer)).ToList();
            activity.Xml = ruleflow.DefinitionsXml?.Trim('\r');
            foreach (var item in flows)
            {
                switch (item.FlowType)
                {
                    case "bpmn:SequenceFlow":

                        activity.SequenceFlows.Add(
                            new SequenceFlow()
                            {
                                sourceId = item.SourceId,
                                targetId = item.TargetId,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    conditionexpression = item.Conditionexpression
                                }
                            });
                        break;

                    case "bpmn:EndEvent":
                        activity.EndEvents.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass,
                                }
                            });
                        break;

                    case "bpmn:StartEvent":
                        activity.StartEvents.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });

                        break;

                    case "bpmn:ExclusiveGateway":
                        activity.GateWays.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:ParallelGateway":
                        activity.GateWays.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:InclusiveGateway":
                        activity.GateWays.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:EventBasedGateway":
                        activity.GateWays.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:ComplexGateway":
                        activity.GateWays.Add(

                            new GateWay
                            {
                                sourceId = item.SourceId,

                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:Task":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                id = item.bpmnid,
                                Flowname = item.Flowname,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass,
                                    NodeProcessParams = item.NodeProcessParams
                                }
                            });
                        break;

                    case "bpmn:BusinessRuleTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:ReceiveTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:UserTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:ServiceTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:ManualTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:SendTask":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                    flowscript = item.NodeProcessScript,
                                    flowscripttype = item.NodeProcessScriptType,
                                    NodeProcessClass = item.NodeProcessClass
                                }
                            });
                        break;

                    case "bpmn:CallActivity":
                        activity.Tasks.Add(

                            new IoTSharp.Models.Rule.BaseTask
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:IntermediateCatchEvent":
                        activity.EndEvents.Add(

                            new BpmnBaseObject
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:IntermediateThrowEvent":
                        activity.EndEvents.Add(

                            new BpmnBaseObject()
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:Lane":
                        activity.Containers.Add(

                            new BpmnBaseObject
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:Participant":
                        activity.Containers.Add(

                            new BpmnBaseObject
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:DataStoreReference":
                        activity.DataStoreReferences.Add(

                            new BpmnBaseObject
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    case "bpmn:SubProcess":
                        activity.SubProcesses.Add(

                            new BpmnBaseObject
                            {
                                Flowname = item.Flowname,
                                id = item.bpmnid,
                                bpmntype = item.FlowType,
                                BizObject = new FormBpmnObject
                                {
                                    Flowid = item.FlowId.ToString(),
                                    Flowdesc = item.Flowdesc,
                                    Flowtype = item.FlowType,
                                    Flowname = item.Flowname,
                                }
                            });
                        break;

                    default:
                        BpmnBaseObject node = new BpmnBaseObject
                        {
                            BizObject = new FormBpmnObject
                            {
                                Flowid = item.FlowId.ToString(),
                                Flowdesc = item.Flowdesc,
                                Flowtype = item.FlowType,
                                Flowname = item.Flowname,
                            },
                            bpmntype = item.FlowType,
                            id = item.FlowId.ToString(),
                        };
                        activity.DefinitionsDesc = ruleflow.RuleDesc;
                        activity.RuleId = ruleflow.RuleId;
                        activity.DefinitionsName = ruleflow.Name;
                        activity.DefinitionsStatus = ruleflow.RuleStatus ?? 0;

                        activity.BaseBpmnObjects ??= new List<BpmnBaseObject>();
                        activity.BaseBpmnObjects.Add(node);
                        break;
                }
            }
            return new ApiResult<IoTSharp.Models.Rule.Activity>(ApiCode.Success, "Ok", activity);
        }

        [HttpPost]
        public async Task<ApiResult<dynamic>> Active([FromBody] JsonObject form)
        {
            if (form is null || form.Count == 0)
            {
                return new ApiResult<dynamic>(ApiCode.InValidData, "workflow payload is invalid", null);
            }

            form.TryGetPropertyValue("form", out var formdata);
            var ruleToken = form.SelectByPath("extradata.ruleflowid")?.GetStringValue();
            if (formdata is null || string.IsNullOrWhiteSpace(ruleToken) || !Guid.TryParse(ruleToken, out var ruleid))
            {
                return new ApiResult<dynamic>(ApiCode.InValidData, "workflow payload is invalid", null);
            }

            var d = formdata.ToClrObject();
            if (d is null)
            {
                return new ApiResult<dynamic>(ApiCode.InValidData, "workflow payload is invalid", null);
            }



            if (!await VisibleRules().AnyAsync(r => r.RuleId == ruleid))
                return new(ApiCode.CantFindObject, "找不到该规则。", null);
            var testabizId = Guid.NewGuid().ToString(); //根据业务保存起来，用来查询执行事件和步骤
            List<FlowOperation> result;
            try
            {
                result = await _flowRuleProcessor.RunFlowRules(ruleid, d, Guid.Empty, FlowRuleRunType.TestPurpose, testabizId);
            }
            catch (UnauthorizedAccessException)
            {
                return new(ApiCode.DoNotAllow, RuleScriptPolicy.Denied, null);
            }
            if (result == null) return new(ApiCode.CantFindObject, "找不到该规则。", null);
            _context.SaveFlowResult(Guid.Empty, ruleid, result);
            return new ApiResult<dynamic>(ApiCode.Success, "test complete", result.OrderBy(c => c.Step).
                Where(c => c.BaseEvent.Bizid == testabizId).ToList()
                .GroupBy(c => c.Step).Select(c => new
                {
                    Step = c.Key,
                    Nodes = c
                }).ToList());
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="m"></param>
        /// <returns></returns>

        [HttpPost]
        public async Task<ApiResult<PagedData<BaseEventDto>>> FlowEvents([FromBody] EventParam m)
        {
            m ??= new EventParam();
            m.Offset = Math.Max(m.Offset, 0);
            m.Limit = Math.Clamp(m.Limit < 1 ? 10 : m.Limit, 1, 100);
            var events = VisibleEvents();
            Expression<Func<BaseEvent, bool>> condition = x => true;
            if (!string.IsNullOrEmpty(m.Name))
            {
                condition = condition.And(x => x.EventName.Contains(m.Name));
            }

            if (m.CreatTime != null && m.CreatTime.Length == 2)
            {
                condition = condition.And(x => x.CreaterDateTime > m.CreatTime[0] && x.CreaterDateTime < m.CreatTime[1]);
            }

            if (m.RuleId != null)
            {
                condition = condition.And(x => x.FlowRule.RuleId == m.RuleId);
            }

            if (m.Creator != null && m.Creator != Guid.Empty)
            {
                condition = condition.And(x => x.Creator == m.Creator.Value);
            }

            var result = events.OrderByDescending(c => c.CreaterDateTime).Where(condition)
                .Skip((m.Offset) * m.Limit).Take(m.Limit).Select(c => new BaseEventDto
                {
                    Name = c.FlowRule.Name,
                    Bizid = c.Bizid,
                    CreaterDateTime = c.CreaterDateTime,
                    Creator = c.Creator,
                    EventDesc = c.EventDesc,
                    EventId = c.EventId,
                    EventStaus = c.EventStaus,
                    EventName = c.EventName,
                    MataData = c.MataData,
                    RuleId = c.FlowRule.RuleId,
                    Type = c.Type
                }).ToList();

            foreach (var item in result)
            {
                item.CreatorName = await GetCreatorName(item);
            }
            return new ApiResult<PagedData<BaseEventDto>>(ApiCode.Success, "OK", new PagedData<BaseEventDto>
            {
                total = events.Count(condition),
                rows = result
            });
        }

        private async Task<string> GetCreatorName(BaseEventDto dto)
        {
            if (dto.Type == FlowRuleRunType.Normal)
            {
                return _context.Device.SingleOrDefault(c => c.Id == dto.Creator)?.Name;
            }
            else
            {
                return (await _userManager.FindByIdAsync(dto.Creator.ToString()))?.UserName;
            }
        }

        [HttpGet]
        public ApiResult<dynamic> GetFlowOperations(Guid eventId)
        {
            var profile = this.GetUserProfile();
            var _event = VisibleEvents().AsNoTracking().Include(c => c.FlowRule).SingleOrDefault(c => c.EventId == eventId);
            if (_event is null || _event.FlowRule is null)
            {
                return new ApiResult<dynamic>(ApiCode.CantFindObject, "can't find that event", null);
            }

            var ruleId = _event.FlowRule.RuleId;
            var flows = _context.Flows.Where(c => c.FlowRule.RuleId == ruleId && c.Tenant.Id == profile.Tenant
                && c.Customer.Id == c.FlowRule.Customer.Id);
            var _operations = _context.FlowOperations.AsNoTracking().Include(c => c.Flow)
                .Where(c => c.BaseEvent.EventId == eventId && c.FlowRule.RuleId == ruleId
                    && (c.Flow == null || flows.Any(f => f.FlowId == c.Flow.FlowId))).ToList();
            var sf = flows.Where(c => c.FlowType == "bpmn:SequenceFlow").ToArray();
            var links = new List<dynamic>();
            var nodes = new List<string>();
            foreach (var item in sf)
            {
                var target = _operations.FirstOrDefault(c => c.Flow?.bpmnid == item.TargetId && c.Flow != null);
                var source = _operations.FirstOrDefault(c => c.Flow?.bpmnid == item.SourceId && c.Flow != null);
                if (target != null && source != null)
                {

                    links.Add(new { source = source.Flow.Flowname ?? source.bpmnid, target = target.Flow.Flowname ?? target.bpmnid, value = (target.AddDate - source.AddDate).Value.TotalMilliseconds });
                    var _sourcename = source.Flow.Flowname ?? source.bpmnid;
                    var _targetname = target.Flow.Flowname ?? target.bpmnid;
                    if (nodes.All(c => c != _sourcename))
                    {
                        nodes.Add(_sourcename);
                    }
                    if (nodes.All(c => c != _targetname))
                    {
                        nodes.Add(_targetname);
                    }
                }
            }
            var steps = _operations.OrderBy(c => c.Step).
                ToList()
                .GroupBy(c => c.Step).Select(c => new
                {
                    Step = c.Key,
                    Nodes = c
                }).ToList();
            return new ApiResult<dynamic>(ApiCode.Success, "OK", new
            {
                steps,
                charts = new
                {
                    sankey = new { links, nodes = nodes.Select(c => new { name = c }).ToList() }
                }
            });
        }

        [HttpGet]
        public ApiResult<dynamic> GetExecutors()
        {
            return new ApiResult<dynamic>(ApiCode.Success, "OK", _helper.GetTaskExecutorList().Select(c => new { label = c.Key, value = c.Value.FullName }).ToList());
        }

        [HttpPost]
        public async Task<ApiResult<PagedData<RuleTaskExecutor>>> Executors(QueryDto m)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var rte = _context.RuleTaskExecutors.Where(x => x.ExecutorStatus > -1 && x.Tenant.Id == profile.Tenant
                && (!scoped || x.Customer.Id == profile.Customer)).OrderByDescending(x => x.AddDateTime);
            var pd = new PagedData<RuleTaskExecutor>
            {
                total = await rte.CountAsync(),
                rows = await rte.Skip((m.Offset) * m.Limit).Take(m.Limit).ToListAsync()
            };
            return new ApiResult<PagedData<RuleTaskExecutor>>(ApiCode.Success, "OK", pd);
        }

        [HttpGet]
        public async Task<ApiResult<RuleTaskExecutor>> GetExecutor(Guid Id)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var executor = await _context.RuleTaskExecutors.SingleOrDefaultAsync(c => c.ExecutorId == Id && c.Tenant.Id == profile.Tenant
                && (!scoped || c.Customer.Id == profile.Customer));

            if (executor != null)
            {
                return new ApiResult<RuleTaskExecutor>(ApiCode.Success, "Ok", executor);
            }
            return new ApiResult<RuleTaskExecutor>(ApiCode.CantFindObject, "cant't find that object", null);
        }

        [HttpGet]
        public async Task<ApiResult<bool>> DeleteExecutor(Guid Id)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var executor = await _context.RuleTaskExecutors.SingleOrDefaultAsync(c => c.ExecutorId == Id && c.Tenant.Id == profile.Tenant && (!scoped || c.Customer.Id == profile.Customer));

            if (executor != null)
            {
                executor.ExecutorStatus = -1;
                _context.RuleTaskExecutors.Update(executor);
                await _context.SaveChangesAsync();
                return new ApiResult<bool>(ApiCode.Success, "Ok", true);
            }
            return new ApiResult<bool>(ApiCode.CantFindObject, "cant't find that object", false);
        }

        [HttpPost]
        public async Task<ApiResult<bool>> UpdateExecutor(RuleTaskExecutor m)
        {
            var profile = this.GetUserProfile();
            var scoped = CustomerScoped;
            var executor = await _context.RuleTaskExecutors.SingleOrDefaultAsync(c => c.ExecutorId == m.ExecutorId && c.Tenant.Id == profile.Tenant && (!scoped || c.Customer.Id == profile.Customer));
            if (executor != null)
            {
                executor.DefaultConfig = m.DefaultConfig;
                executor.ExecutorDesc = m.ExecutorDesc;
                executor.ExecutorName = m.ExecutorName;
                executor.TypeName = m.ExecutorName;
                executor.Path = m.Path;
                executor.Tag = m.Tag;
                _context.RuleTaskExecutors.Update(executor);
                await _context.SaveChangesAsync();
                return new ApiResult<bool>(ApiCode.Success, "Ok", true);
            }
            return new ApiResult<bool>(ApiCode.CantFindObject, "cant't find that object", false);
        }

        [HttpPost]
        public async Task<ApiResult<bool>> AddExecutor(RuleTaskExecutor m)
        {
            var profile = this.GetUserProfile();
            var executor = new RuleTaskExecutor();
            executor.DefaultConfig = m.DefaultConfig;
            executor.ExecutorDesc = m.ExecutorDesc;
            executor.ExecutorName = m.ExecutorName;
            executor.TypeName = m.ExecutorName;
            executor.Path = m.Path;
            executor.Tag = m.Tag;
            executor.AddDateTime = DateTime.UtcNow;
            executor.Creator = User.GetUserId();
            executor.ExecutorStatus = 1;
            _context.JustFill(this, executor);
            _context.RuleTaskExecutors.Add(executor);
            var rest = await _context.SaveChangesAsync();
            return new ApiResult<bool>(ApiCode.Success, "Ok", rest > 0);
        }

        [HttpPost]
        public async Task<ApiResult<RuleTaskExecutorTestResultDto>> TestTask(RuleTaskExecutorTestDto m)
        {
            if (m == null || m.ruleId == Guid.Empty || m.flowId == Guid.Empty)
                return new(ApiCode.InValidData, "无效的节点。", null);
            if (!await HasNodeAsync(m.ruleId, m.flowId))
                return new(ApiCode.CantFindObject, "找不到该节点。", null);
            try
            {
                var result = await _flowRuleProcessor.TestScript(m.ruleId, m.flowId, m.Data);
                if (!result.IsExecuted) return new(ApiCode.InValidData, "该节点未执行。", null);
                return new(ApiCode.Success, "Ok", new RuleTaskExecutorTestResultDto { Data = result.Data });
            }
            catch (UnauthorizedAccessException)
            {
                return new(ApiCode.DoNotAllow, RuleScriptPolicy.Denied, null);
            }
        }

        [HttpPost("RuleCondition")]
        public async Task<ApiResult<ConditionTestResult>> RuleCondition([FromBody] RuleTaskFlowTestResultDto m)
        {
            if (m is null || string.IsNullOrWhiteSpace(m.Data) || m.ruleId == Guid.Empty || m.flowId == Guid.Empty)
            {
                return new ApiResult<ConditionTestResult>(ApiCode.InValidData, "rule condition payload is invalid", null);
            }

            if (!await HasNodeAsync(m.ruleId, m.flowId))
                return new(ApiCode.CantFindObject, "找不到该节点。", null);
            var data = JsonObjectSerializer.DeserializeExpando(m.Data);
            if (!data.Any())
            {
                return new ApiResult<ConditionTestResult>(ApiCode.InValidData, "rule condition payload is invalid", null);
            }

            var result = await _flowRuleProcessor.TestCondition(m.ruleId, m.flowId, data);
            return new ApiResult<ConditionTestResult>(ApiCode.Success, "Ok", result);
        }
    }
}
