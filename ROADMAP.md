# IoTSharp 执行路线图

审查版本：2026-12-12（Asia/Shanghai）

本文档是 IoTSharp 的路线总览。交付编号、详细任务、依赖、证据和停止条件见 [详细路线图](docs/roadmaps/iotsharp-roadmap-details.md)。本路线图只把已核对的范围作为计划依据，不把 API 存在、模拟回执、局部测试或进程健康写成生产完成。

## 反驳审查结论

当前工作窗口不是全面扩展 RuleChain。路线图保留 O1 到 O4、再到 O5 的生产验证顺序，同时把实现推进和最终现场验证分开。O1 到 O5 的控制面、契约、测试、文档和受控 fixtures 可以持续开发。真实业务清单、业务评审、真机或现场回执集中到[最终验证路线图](docs/roadmaps/final-validation-roadmap.md)，用于生产完成声明，不作为无关实现工作的前置阻塞。

这个顺序不能因为 Node-RED 画布易用或 ThingsBoard 规则能力成熟而跳过。规则链必须建立在真实设备、真实业务归属、真实采集数据和真实运行时回执之上，否则增加节点、画布和脚本数量只会扩大无法验证的表面积。

规则链仍然值得提前做一项小范围工作。当前设备健康验收需要能可靠读取规则事件和最小执行证据，现有规则事件查询合同和旧执行记录不足以支撑 O1 到 O4 的诊断。这个工作属于现有正确性修复和证据桥接，不提前启动完整 M6。

## 产品方向和领域边界

IoTSharp 面向存量设备和分布式现场，重点是设备状态监测、故障定位、维护验证和有证据的预测运维。平台保持行业中立，收费站设备健康是第一个验证范围。

平台分成三层。

1. 接入与采集层使用 Product、Device、Asset、Gateway、EdgeNode 和 Collection Template。
2. 实时规则层使用 Telemetry、Attribute、Event、Alarm、RuleChain 和短动作分发。
3. 运营与发布层使用配置版本、软件包、OTA、灰度、回滚、任务确认和审计。

AI 是横切能力。AI 只能经过平台权限、租户隔离、审计、领域服务和 MCP 边界使用平台能力。Tomur 是可选的离线 Provider，Sezika 是本体工程轨道的可选类型化判断引擎。

RuleChain 只处理实时消息、数据转换、路由、上下文富化、告警、遥测/属性/事件发布和短动作。软件发布、配置发布、OTA、审批、灰度、回滚、人工任务、定时等待和长周期补偿归 Release Center 或其他明确的运营领域。

## 状态和证据口径

路线图同时记录平台实现状态和生产证据状态。两者不能相互替代。

| 标签 | 平台实现含义 |
| --- | --- |
| `✅` | 平台代码、模型或契约已经具备，并有对应的本地、合同或集成验证记录 |
| `🚧` | 已经进入当前执行窗口 |
| `⬜` | 已确定范围，排队推进 |
| `⏸️` | 暂缓，等待业务、数据或外部项目决定 |
| `🕒` | 设计池或后续候选，不进入当前窗口 |
| `🗑️` | 删除或停止扩展 |

生产证据使用以下文字单独记录。

- `未验收` 表示没有真实业务对象、真实执行端或现场交叉证据。
- `部分验收` 表示有跨仓、合同或执行端验证，但仍缺现场业务闭环。
- `现场验收` 表示选定范围内保留了真实对象、时间窗口、执行端日志、回执、审计和责任人确认。

演示种子、Synthetic 运行时、合成消息和测试客户端伪造的回执不计入 O2 到 O4 的生产证据。

## 里程碑总览

| 里程碑 | 平台状态 | 生产证据 | 重新核定的目标 |
| --- | --- | --- | --- |
| M0 | `✅` | 部分验收 | 固定 Product、Device、Asset、Gateway、EdgeNode、Collection Template、RuleChain 和 Release Center 的边界 |
| M1 | `✅` | O1 未验收 | 清理旧领域命名，建立 Product、Device、Asset 的业务边界 |
| M2 | `✅` | O2 未验收 | 固化 EdgeNode、EdgeTask、回执和跨仓契约，等待真实运行时交叉验证 |
| M3 | `✅` | O3 未验收 | 让 Collection Template 生成可执行的采集配置版本 |
| M4 | `✅` | O3/O4 未验收 | 具备配置版本、最小软件包、回执、失败重试和断网续传的平台基线 |
| M5 | `✅` | O4 未验收 | 具备 Release Center 控制面、任务、回执、审计和回滚 API 基线，完整工作台、执行端切换和现场回滚仍属于 O4 |
| M6 | `⏸️` | O5 未开始 | O4 后分阶段产品化 RuleChain 的消息、关系、节点、版本、仿真、trace 和有界运行 |
| P | `✅` | 按协议和平台测试验收 | CoAP route 化轨道已收口，保持 MQTT 现有入口 |
| T | `🚧` | 部分验收 | 验证 SonnetDB 单依赖交付和平台集成边界 |
| E | `⬜` | 未验收 | 硬化 IoTEdge 与 IoTEmbedded 的发布、测试、资源和诊断能力 |
| A | `🚧` | 未验收 | 已有消费侧验证工作，继续验证在线/离线 AI Provider 和内网部署 |
| K | `⬜` | 未验收 | 以设备、告警和维修工单为首个本体工程试点 |

M1 到 M5 的 `✅` 只表示平台基线。M2 到 M5 的真实 Gateway、IoTEdge、IoTEmbedded、现场采集、观察窗口和回滚结果仍按 O2 到 O4 单独验收。M5 的名称采用“控制面/API 基线”，避免把未完成的完整 Release Center 工作台写成已交付产品。

## 当前执行窗口

当前执行窗口推进 O2 控制面和验证准备，同时保留 O1 业务模型的证据边界。业务清单、责任人和数据语义没有确认时，不在数据库中臆造 Product、Asset 或 Device 归属。缺少这些最终验证输入时，继续推进控制面、契约、测试和文档工作，生产对象创建和生产完成声明留在最终验证路线图。

| 顺序 | 状态 | 工作 | 完成证据 |
| --- | --- | --- | --- |
| O1 | `🚧` | 实现 Product 能力、Asset 层级、Device 绑定和状态合同 | 本地/合同/集成验证持续推进，最终业务清单和评审回执转入最终验证路线图 |
| O2 | `🚧` | 实现 Gateway/EdgeNode 注册、心跳、能力、任务和诊断合同 | 已增加 HealthProbe 创建、任务状态/回执/观测按任务范围过滤、注册运行时实例绑定、跨 provider 迁移修正和 SQLite/MySQL/SonnetDB 回归；真实运行时日志、连续心跳窗口和平台回执仍转入最终验证路线图 |
| O3 | `🚧` | 实现 Collection Template 和不可变配置版本 | 已开始补强模板发布目标身份校验，版本、哈希和收敛测试持续推进，真实点位结果转入最终验证路线图 |
| O4 | `⬜` | 实现 Release Center canary、暂停、恢复和 rollback 行为 | 本地和受控测试持续推进，真实批次、观察窗口和回滚结果转入最终验证路线图 |
| O5 | `⏸️` | 以真实规则流量增强 RuleChain | 草稿隔离、发布版本、节点 trace、失败回放、权限审计、背压和失败定位 |

2027-01-01 的 O1 控制面增量已接入现有 Product、Asset 和 Device 路径。Asset 支持父子层级、业务责任引用和维护口径，Device 支持 Product 与 Asset 绑定，点位关系保留 semantic-core 追踪字段，设备详情提供 `device-state-v1` 状态快照。生产业务清单、评审回执和现场验收仍按 FV-0/FV-1 保持 `UNKNOWN` 或 `NOT_RUN`。

2027-01-01 已启动 O2 平台实现。管理端可通过 `/api/EdgeTask/HealthProbe/{deviceId}` 创建受控 `HealthProbe`，执行端通过既有 `edge-task-v1` 拉取并使用 `X-Edge-Access-Token` 回执，管理端可按设备读取诊断任务状态和 `health-observation-v1` 观测。SQLite 集成测试覆盖创建、拉取、`Accepted → Running → Succeeded` 回执、审计和错误探测类型。真实 Gateway/EdgeNode 仍按 FV-2 保持 `NOT_RUN`。

### 当前优先事项

| 编号 | 状态 | 事项 | 说明 |
| --- | --- | --- | --- |
| #100、#102 | `⬜` | CI 与云边矩阵 | 仍待可复现 CI 和跨仓交付矩阵 |
| #103 | `🚧` | SonnetDB 实际使用路径回归 | [194 部分验收](docs/design/sonnetmq-194-validation-20261226.md)通过 EF 属性差量写入、时序批量确认、消息消费及积压诊断。联合备份恢复和部署回退仍待实测 |
| #101、#106 | `🚧` | MCP 隔离和凭据隔离 | 稳定 ID/目录过滤、属性脱敏和回归测试已具备，MCP 调用审计、受管凭据引用、生产跨租户和轮换证据仍待补齐 |
| #105 | `✅` | 现网查询合同 | 告警 `ClearDateTime`、规则事件 `RuleId` 和 `limit=0` 已归一化并有 HTTP/合同回归 |
| #104 | `🚧` | 统一在线统计与新鲜度 | 在线统计来源、新鲜度和读取时间已具备，设备功能/维护状态和现场口径仍待补齐 |
| #110 | `🚧` | LaneApp Product、Device、Asset 和状态映射 | 先确认现有对象和外设身份，不创建平行设备目录 |
| #111 | `✅` | health-observation-v1 合同和旧状态兼容映射 | 合同、质量/过期语义、旧状态映射和回归测试已完成，真实周期采集仍待 O3 现场验证 |
| #112 | `🚧` | 设备健康工作台 | 客户范围快照、Asset 筛选、时间线质量/新鲜度和失败反馈已补齐，统一现场时间线、影响范围和工作流验证待继续 |
| #120~#121 | `🚧` | O2 平台诊断控制面与真实 Edge 运行时边界 | 平台已完成 HealthProbe、实例寻址、任务级结果过滤和跨 provider 回归；IoTEdge 缓存、重连和断网恢复以及真实运行时证据仍待各自仓库和 FV-2 |
| #130 | `✅` | Collection Template 和配置收敛控制面 | 模板启用点位校验、能力兼容性预检、不可变版本、哈希和发布任务已有平台/SQLite 验证，真实点位与执行端收敛仍待 O3 |
| #140~#141 | `🚧` | Release Center 工作台和执行端切换恢复 | 发布详情已有执行回执和重试状态，完整前端和真实 canary/rollback 仍待验收 |
| #150 | `⏸️` | RuleChain 最小增强跟踪项 | O4 后进入 M6-A，跟踪 M6-A 到 M6-D 的现场增强，不作为 M6-A 的前置 |
| #151~#171 | `⬜` | 故障事件、维护结果、AI 诊断、健康基线和第二站复制 | 依赖真实业务数据和现场验收 |

## M6 的重新分层

M6 不再作为一次性的大功能包推进。它拆成有门槛的阶段，每一阶段都必须有上一阶段的证据。

| 阶段 | 依赖 | 重点 | 明确不纳入 |
| --- | --- | --- | --- |
| M6-A 运行时合同 | O4 | RuleMessage、RuleRelation、NodeManifest、一次执行、最小 trace | AI、复杂连接器、持久工作流 |
| M6-B 作者体验 | M6-A | 节点搜索、分类、Schema 配置、连线校验、缩放导航、仿真、Debug、子链 | 任意 npm 安装、自由全局状态 |
| M6-C 规则版本 | M6-A、M6-B | 草稿、校验、仿真、批准、不可变版本、绑定、差异和规则版本回滚 | ReleasePackage、OTA、灰度和长周期审批 |
| M6-D 有界运行器 | M6-A、真实流量和失败数据 | timeout、取消、重试、队列、背压、顺序、幂等和失败重放 | NiFi 全套持久 FlowFile 平台 |
| M6-E AI/MCP | M6-A 至 M6-D，#090 或 #101/#106 分别满足 | 只读解释、受控动作、Provider、权限、审计和人工确认 | 模型直接查库或静默写设备 |

外部产品只作为设计参照和验收标准。ThingsBoard 提供消息 envelope、关系路由和生产队列的参照。Node-RED 提供 palette、画布、调试和节点包的参照。NiFi 提供 Relationship、Connection、队列和背压的参照。EMQX 提供 MQTT 事件、SQL/FOREACH 和模拟测试的参照。n8n 提供节点版本、执行回放和脱敏的参照。Camel 提供扩展契约和可测试执行器的参照。IoTSharp 不引入这些产品的完整运行时、云服务矩阵或通用工作流领域。

### M6 的不变边界

- RuleMessage 只设置一个 primary originator，Product、Asset、Gateway、EdgeNode 作为受控上下文，避免多个对象同时被误解为消息来源。
- Success、Failure、Timeout、Error 和 Unmatched 作为核心结果语义。True、False、Matched 和业务自定义关系由节点 manifest 声明，避免所有节点显示无效端口。
- 标准节点优先覆盖过滤、路由、转换、质量和时间标准化、上下文富化、告警、通知、遥测/属性/事件发布、HTTP/MQTT 小范围外部调用、Debug、Trace 和 Stop。
- 脚本继续兼容，统一经过 `IRuleScriptEngine`、manifest、权限、输入输出 Schema、超时、资源限制和审计。脚本不依赖隐式全局状态。
- “发布”在 RuleChain 中只表示遥测、事件、告警、通知或短 RPC 等消息/短动作。软件包、配置、OTA、灰度、审批和回滚仍由 Release Center 管理。
- 规则版本的回滚只切换 RuleChainVersion 绑定。它不创建 ReleaseTask，也不替代软件或配置回滚。

## IoTSharp 的优势和必须补齐的短板

IoTSharp 已经处在 IoT 控制面内部，平台具备整合 Product、Device、Asset、Gateway、EdgeNode、Collection Template、Telemetry、Alarm、权限、租户、审计和 Release Center 上下文的条件。这是独立 Node-RED、NiFi 或 Camel 运行时需要额外集成才能获得的潜在优势，统一证据链仍待 O1 到 O5 验证。

当前短板集中在历史模型和运行时治理。`FlowRule` 与 `Flow` 仍承载公开语义，节点和连线混存，执行器按语言和类型名硬编码，消息没有统一 envelope，关系缺少失败和超时语义，草稿和生产版本没有清晰隔离，FlowOperation 缺少稳定 trace、耗时、输入输出和副作用，运行器缺少统一的 timeout、取消、重试、背压和幂等策略。现有测试主要证明入口和事件记录，尚未证明复杂节点分支和生产失败路径。

M6 的核心成功标准是设备健康规则证据链。原始点位进入规则，规则生成状态或告警，平台能够按 trace、RuleChainVersion、Device、Asset 和时间范围回看。告警与维护记录的联查依赖 #151，在 M6 之外单独验收。节点数量、脚本语言数量和画布视觉效果不作为主要完成指标。

## 详细路线图和规范同步

- [详细路线图](docs/roadmaps/iotsharp-roadmap-details.md) 保留 M0 到 M6、O1 到 O5、P/T/E/A/K 和删除项的详细任务、依赖及验收。
- [领域模型重整](docs/docs/architecture/domain-model-realignment.md) 记录 Product、Device、Asset、Gateway、EdgeNode、Collection Template 和 RuleChain 的边界。
- [生产闭环验收](docs/docs/operations/production-loop-acceptance.md) 当前记录 O1 到 O4 的证据要求。O4 通过后新增 O5 规则链证据清单。
- [规则链用户指南](docs/docs/user-guide/rules-and-scenarios.md) 只描述实时数据、告警和短动作，不能扩写成发布或长周期工作流指南。
- [界面重构路线图](docs/design/iotsharp-ui-redesign-roadmap.md) 将设备健康、Edge、Collection、Release 和 O4 后的 M6 设计工作保持同一顺序。

## 删除和停止扩展

- 不做全量重写。
- 不把 RuleChain 改成长周期工作流、审批、人工任务、定时等待、补偿或发布编排引擎。
- 不复制完整 Node-RED、ThingsBoard、NiFi、EMQX、n8n 或 Camel 产品线。
- 不把 Device 当 Product 模板、Asset 树或 Release Scope 的替代品。
- 不让 AI 直接访问数据库或绕过权限、租户隔离和审计。
- 不因为清理依赖而删除 `NSwag.AspNetCore`、`RulesEngine`、`Jint` 或已有数据库 provider。
- `CollectionTask` 只作为历史草稿和迁移来源。正式配置主模型使用 Collection Template、Collection Configuration Version 和 EdgeTask。
- `FlowRule`、`Flow`、`Mata/MataData`、`Excutor` 只作为历史存储、兼容适配或迁移来源。新公开模型统一使用 RuleChain 语言。

## 推进门禁

任何路线项进入下一阶段前，必须同时说明目标范围、依赖、平台验证、跨仓验证、真实执行端验证和现场业务证据。缺少任一层时使用 `NOT_RUN`、`UNKNOWN` 或 `BLOCKED`，不使用“基本完成”替代缺证据状态。

当前结论是 O1 仍为唯一生产主线。M6-A 只在 O4 真实灰度与回滚完成后进入正式实现。影响规则事件读取、租户授权或健康验收的现有缺陷可以在 O1 阶段修复，但修复范围必须保持为证据和正确性门禁，不扩展为完整 RuleChain 功能包。
