# IoTSharp 本次路线规划交接

## 2026-12-22（Asia/Shanghai）SonnetMQ 原生可靠收件箱

- 将主遥测的可靠消费凭证、业务处理决定、连续确认和异常恢复接入 SonnetMQ 服务端原生收件箱。IoTSharp 保留租户、设备、测点和规则语义。服务端可绑定同实例 SonnetDB 时序库并核验 SDBR3 逐点回执。
- IoTSharp master 基线为 `6bd40b36`。本轮完成 SonnetMQ 适配、稳定业务/动作标识、迁移与只读审计工具、契约测试和 194 现场回读。应用 Release 定向回归 257 通过、7 跳过、0 失败。全量、NativeAOT、断电、长期压力和外部动作独立验收仍未执行。
- 194 已运行原生收件箱版本。主遥测在 606 秒观察中确认 2,973,440 条，净消化 2,655,291 条。未挂载旧 SQLite 账本，现场证据保存在 `releases/inbox-01a299bd`。提交、推送和远端 SHA 以本次 Git 回执为准。

## 2026-12-12（Asia/Shanghai）O1/O2/O4 控制面并行实现

- 按 O1→O4 顺序启动并监督 6 个互不重叠任务。任务范围分别覆盖 Asset-Device 关系、EdgeNode 过期心跳、Release Center 批次观测、health-observation-v1 来源校验、Release Center 前端批次展示和首页在线快照新鲜度。
- Asset 关系读取和写入现在按当前租户、客户及未删除 Device 过滤。Edge RuntimeStatus 对 Registered、Running 和 Degraded 的过期心跳返回 Offline，保留 Pending、Failed 等明确状态，并按 UTC 语义处理 SQLite 读回的未标记时间。health-observation-v1 在 source.type=Device 时要求 source.id 与 deviceId 一致。
- Release Center 新增 `GET /api/ReleaseCenter/Plans/{id}/Batches`，返回每批待处理、活动、成功、失败、已下发、终态和最近回执统计。前端详情页显示批次观察，并对加载中、空结果和失败提供状态及重试。
- 看板缓存根据记录的读取时间返回 `fresh`、`stale` 或 `unknown`。未创建或修改真实 Product、Asset、Device、Gateway 或 EdgeNode 生产对象，未启动现场发布、canary 或 rollback。
- 验证结果。Debug 构建的 IoTSharp 和 IoTSharp.Test 均为 0 错误。HealthObservation 6/6、EdgeRuntimeStatus 1/1、HomeKanbanFreshness 3/3 PASS。Asset 关系回归 2/2 PASS。Release Center 批次回归 1/1 PASS。完整 IoTSharp.Test 回归 368 PASS、13 SKIP、0 FAIL。前端定向 ESLint 和 Vite production build PASS。`git diff --check` PASS。
- 当前工作树仍有未提交改动，未推送。真实业务清单、真实 EdgeNode 连续心跳、真实点位收敛、观察窗口、canary 和回滚证据仍为 `UNKNOWN` 或 `NOT_RUN`。本轮构建产生的常规 `bin`、`obj` 和前端 `dist` 输出属于既有忽略目录，未纳入交付。

## 2026-12-10（Asia/Shanghai）构建问题修复与最终本地回归

- 修复 SonnetMQ 普通失败重试/`.errors` 死信、部分遥测写入 `.recovery` 停放与 ingestion-key 重放、规则阶段拒绝停位；恢复测试覆盖 5/5 PASS。
- 修复客户看板告警计数与旧 `GetKanBanCacheAsync` CLR 重载兼容；健康观测、发布观测和客户隔离改动保持在同一交付批次。
- 最终本地证据：平台测试 350 PASS、13 SKIP；JsonDB 55/55 PASS；完整 solution Release build PASS（0 错误、既有 CA1416 警告）；ClientApp Vite production build PASS；本批 C# 定向 format PASS，暂存区 `git diff --cached --check` PASS。
- 全仓 `dotnet format` 仍会命中未改动历史文件的既有格式/行尾问题；推送后的 GitHub `CI` workflow（.NET 10 build/basic tests + JsonDB tests）PASS；Node 22/24 前端 workflow、provider matrix、full-ci、生产/现场验收仍为 UNKNOWN/NOT_RUN。

## 2026-12-09（Asia/Shanghai）并行推进 #111/#112/#140

- 按 O1 主线并行推进三个实现项。#111 新增 `health-observation-v1` 合同，关联 Device、semantic-core 点位和采集来源，保留采样/接收/失效时间、质量和映射版本；缺少足够时间证据时新鲜度为 `Unknown`。合同 DTO、JSON Schema、示例和合同测试已加入 `IoTSharp.Contracts` 与 `IoTSharp.Test`。
- #112 新增只读设备健康工作台 `/iot/health/overview`，通过平台 GraphQL 读取当前客户范围的设备连接、活动、最近活动、告警摘要和 EdgeNode 心跳；支持 Asset ID 筛选、稳定网关 ID 入口、空态和未知状态。菜单和首页能力入口已接入，Vite 开发代理增加 `/graphql`。
- #104 的首页设备卡片改为“活跃快照”，不再把缺失计数或无法读取的状态显示为 0，也不再从活跃数反推离线数。设备健康页分别表达连接和活动状态。
- #140 发布计划详情新增执行回执列表，显示状态、进度、执行端消息、可空 EdgeTask ID、上报时间和最近 500 条上限。切换计划、关闭抽屉和重试时有请求序号保护，旧回执不会覆盖当前计划。
- 验证结果：前端 ESLint 通过；Vite 生产构建通过，3818 modules；健康工作台 Chrome 受控 HTTP/GraphQL 验证 6/6 PASS，覆盖动态菜单、未知状态、Asset 筛选、GraphQL `data+errors`、稳定网关入口和 390px 布局；#111 合同与 GraphQL 定向回归 6/6 PASS；发布中心定向回归 8/8 PASS；`git diff --check` 通过。
- 这些结果属于源码、合同、本地测试和受控浏览器证据。#111 采集入口适配、周期状态落库和历史查询，健康工作台真实后端/生产租户联调，真实 EdgeNode、现场点位、观察窗口、canary 和 rollback 仍为 `NOT_RUN` 或 `UNKNOWN`。本批未提交、未推送，未创建真实 Product、Asset 或 Device 对象。

## 2026-12-09（Asia/Shanghai）#101/#106 和 O2 至 O4 本地回归

- #101 修复 MCP HTTP 初始化回调访问未初始化的 Capabilities 导致 HTTP 500。路由 API key 由工具从当前 HTTP 请求读取，初始化响应的能力声明不含凭据。SQLite HTTP 回归覆盖 tools/list、tools/call、稳定 ID、分页、重名、缺失对象和两个种子租户的双向隔离。
- #106 完成 Asset 设备关系、Edge 列表和详情凭据脱敏。Edge 接入向导从设备身份入口读取 AccessToken，示例 URL 使用占位符。设备和 Edge 的无效令牌响应保持 HTTP 状态及业务码，RPC 应用日志记录安全的设备标识和错误类型。设备管理身份数据、Product token 管理详情及 Edge 注册成功响应仍是现有兼容出口。
- O2/O3 增加运行时和管理端读回、版本与哈希、回执认证主体和审计。O4 覆盖三批软件发布的暂停、恢复、确认及审计，修正 CurrentBatchNo 将未下发批次计入的问题。配置回滚核对唯一有效 assignment 及版本 ID、哈希与审计。
- Release 定向回归 68/68 PASS，0 跳过。Vue 接入向导通过 SFC 解析、脚本和模板编译。现场业务、真实运行时、真实点位、观察窗口及真实发布和回滚继续登记在[最终验证路线图](docs/roadmaps/final-validation-roadmap.md)。持久化 MCP AuditLog 与生产回读仍待独立验证。

## 2026-12-08（Asia/Shanghai）O1 #101/#104/#106/#110/#111 推进

- 继续按 O1 → O2 → O3 → O4 → O5 顺序推进，未创建或修改真实 Product、Asset、Device 生产对象，未启动现场、部署、灰度或回滚操作。
- #101 现有范围测试保持 1/1 PASS。补充的属性策略单元测试与既有 MCP scope 测试合计 8/8 PASS。当前仍没有 MCP HTTP JSON-RPC tools/list/tools/call 回归、持久化 MCP AuditLog、真实跨租户客户端探测或生产审计回读，均为 UNKNOWN。
- FV O2/O3/O4 本地控制面和契约定向回归共 33/33 PASS，覆盖 SQLite HTTP fixture 中的 Edge 注册/心跳/能力/管理端状态读取/Collection 配置拉取、回执合同、任务并发、Collection 配置版本和哈希、Release Center 计划/任务/回执、配置 rollback 与 OTA rollback 约束。该结果属于本地 SQLite 和合同验证，真实运行时、真实点位、canary 观察窗口和现场 rollback 后健康仍为 UNKNOWN/NOT_RUN。
- #106 新增共享 AttributeExposurePolicy，按规范化键名识别 password、secret、token、credential、certificate、private key 和 connection string 等敏感语义。管理端属性投影、MCP 属性读取、设备 token HTTP 属性读取、MQTT attribute request/XML/Binary 读取和 Product token 属性聚合过滤敏感值。设备 token lookup 增加软删除设备过滤，MQTT XML/Binary 请求增加设备范围条件。普通属性继续返回，敏感属性返回空值或不出现在设备属性结果中。
- #104/#111 修正在线看板在线设备数和属性数的刷新路径，真实查询成功时返回计数，首次无缓存或刷新失败时保留空值。DeviceDetailDto.Connected 改为可空，缺少连接快照时不再落成离线。状态、新鲜度、质量、维护态和全量在线率的统一合同仍未完成。
- #110 现有调查材料仍只能作为实现和验证准备的历史背景。2,809 个 Device、1 个 LaneApp Product、0 个 Asset、外设身份、Product 能力字典、Asset 层级、设备绑定、点位语义、责任人和维护口径转入[最终验证路线图](docs/roadmaps/final-validation-roadmap.md)。缺少业务评审或现场回执时，O2 控制面、契约和测试工作继续推进，生产完成状态保持 UNKNOWN。
- 验证命令为 dotnet build IoTSharp\\IoTSharp.csproj -c Release --no-restore --disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -p:StaticWebAssetsEnabled=false -v:minimal，结果 PASS，0 错误、1 个既有 CA1416 警告。定向测试为 dotnet test IoTSharp.Test\\IoTSharp.Test.csproj -c Release --no-restore --disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -p:StaticWebAssetsEnabled=false --filter FullyQualifiedName~AttributeExposurePolicyTests|FullyQualifiedName~DeviceMcpScopeTests，结果 8/8 PASS。
- 当前提交只包含本轮控制面和合同修复。存量明文凭据盘点、轮换、身份详情/Asset/Edge DTO 凭据出口、token 错误日志回显、Product token 明文详情、完整 HTTP/MQTT/Product 端到端回归和现场证据仍需单独收口，不能把本地测试提升为 O1 生产完成。工作树状态、提交和远端同步结果以本轮最终 Git 回执为准。
## 2026-12-07（Asia/Shanghai）#101 MCP scope 门禁推进

- #101 修正 MCP API key scope 查询，改用 CustomerId/TenantId 标量范围，owner 或 AISettings 缺失时 fail-closed，并排除软删除设备。
- 保留旧按名称工具作为兼容入口，重复名称或无对象返回空结果；新增按稳定设备 ID读取状态、全部属性和单个属性的 MCP 工具，跨范围设备返回空结果。
- 新增 SQLite provider profile 回归测试，覆盖 CustomerAdmin、TenantAdmin、同名种子、跨租户设备、软删除设备和孤儿 API key 的授权查询。测试结果为 1/1 PASS，Release 编译通过，0 个错误。
- 本批只验证本地控制面授权查询，不实现持久化 MCP AuditLog，也未覆盖 MCP JSON-RPC 工具级回归、分页/稳定 ID边界或生产跨租户探测和审计回读。O1 仍为 `🚧`，O2 到 O4 为 `⬜`，O5 保持 `⏸️`。

## 2026-12-06（Asia/Shanghai）#105 查询合同与 #100 递归 CI 门禁推进

- 继续 O1 生产启用前的正确性门禁，未创建或修改 Product、Asset、Device 生产对象，也未启动 O2 到 O5 现场操作。
- #105 修正告警 `StartDateTime` 上界比较，统一告警和规则事件列表的空请求、负偏移和 `limit=0` 归一化；`AlarmParam` 的状态、严重程度和来源类型默认筛选改为 `-1`，空筛选不会误收窄到枚举值 0。
- 新增告警集成回归，覆盖 `ClearDateTime`、开始时间范围、空筛选和 `limit=0`；SonnetDB 规则事件回归路径使用 `Limit = 0` 验证空页保护。
- #100 的 `full-ci`、常规 `dotnet-build` 和 `provider-matrix` 工作流改用 `git submodule update --init --recursive`，未改变测试、发布或运行时任务结构。
- 本地 Release 编译通过，0 个错误；指定文件的格式校验通过；最新 `AlarmApiIntegrationTests` 为 1/1 PASS。完整 GitHub Actions、干净 checkout、JsonDB 专项和 provider matrix 仍未在本地或远端执行，记录为 UNKNOWN/NOT_RUN。
- 生产地址、现网租户、LaneApp 业务清单、责任人、真实 Edge、采集配置、灰度和回滚证据仍缺失，O1 继续为 `🚧`，O2 到 O4 为 `⬜`，O5 保持 `⏸️`。
- 当前交付批次仅包含本轮 #105 源码/测试与 #100 工作流修改，Git 提交与远端回执由本轮交付记录确认。

## 2026-12-06（Asia/Shanghai）路线图反驳审查与分层重排

- 重新核对了根路线图、领域约束、生产闭环验收和 RuleChain 当前实现边界。结论是 O1 Product/Asset/Device、O2 真实 Gateway/EdgeNode、O3 Collection 配置收敛、O4 灰度与回滚仍先于完整 RuleChain M6。
- 根 `ROADMAP.md` 已收敛为总览，新增 `docs/roadmaps/iotsharp-roadmap-details.md` 承载 M0~M6、O1~O5、P/T/E/A/K、删除项和详细门禁。M1~M5 的 `✅` 只表示平台基线，合成种子和测试客户端回执不计入现场证据。
- M5 重新命名为 Release Center 控制面/API 基线。M6 拆为 M6-A 运行时合同、M6-B 作者体验、M6-C 规则版本、M6-D 有界运行器和 M6-E AI/MCP。RuleChain 的消息/短动作与 Release Center 的软件、配置、OTA、灰度、审批和回滚边界已明确。
- `AGENTS.md`、`CHANGELOG.md`、领域模型约束和生产闭环验收文档已同步状态口径。生产验收文档增加 O5 门控草案，状态为 `NOT_RUN`，不提升当前生产状态。
- 本轮只修改路线和规范文档，没有修改业务源码、数据库、子模块、部署或生产数据。编译、测试、现场运行和部署验收均为 `NOT_RUN`。
- 已验证 PowerShell 7、文件存在和非空、Markdown 本地链接、无尾随空白以及 `git diff --check`。工作树仍有未提交文档改动，提交与推送未执行。

## 2026-11-28（Asia/Shanghai）IoTSharp Client M1 会话

- 子模块升级至 `IoTSharp/Client main@d5f1ea1a2a696632f45228b9dc719303ff00428f`。客户端接入平台令牌续期，清理已过期或切换实例的会话，区分 401 和 403，兼容平台业务成功码 `10000`。
- Windows 目标构建退出码为 0，有 37 条警告，应用启动到登录页。演示站验证码端点返回 HTTP 200、业务码 `10000` 和两张验证码图。本轮启动的客户端进程已回收。
- C06 实现完成。C07 仍需人工完成演示账号滑块，并读回登录、选设备、最新遥测和退出。运行时续期、自动化测试和其他平台构建待执行。

## 2026-11-28（Asia/Shanghai）IoTSharp Client 接入与 .NET 11 起步

- IoTSharp 父仓通过 `Client/` Git 子模块跟踪 `IoTSharp/Client` 的 `main@6dca11e6d8e498028a5d7f62f6ee6d60771d11c5`，客户端路线图、MAUI 升级和首批源码随该提交交付。
- 客户端采用 .NET SDK `11.0.100` 系列和 MAUI Controls `11.0.10`，目标为 Windows、Android、iPhone 和 Mac Catalyst。子模块内沿用客户端自己的包版本配置。小程序首版按微信小程序规划，单独实现前端并复用 IoTSharp API。
- 已实现桌面并排和窄屏纵向布局、验证码等比例缩放、实例地址切换和登录请求修复，以及登录后首个设备的数据自动加载。`Client/ROADMAP.md` 记录 5 个里程碑及 18 个有序任务，当前下一项为 C06 的令牌续期与过期处理。
- Windows 目标构建通过，命令为 `dotnet build IoTSharp.Client/IoTSharp.Client.csproj -f net11.0-windows10.0.19041.0 -p:TargetFrameworks=net11.0-windows10.0.19041.0 --no-restore`，执行目录为 `Client/`。依赖通过本机代理还原，首次编译输出含 WinRT AOT 兼容性警告。真实业务联调、自动化测试和其他平台构建待执行。本轮启动的构建进程已退出，常规编译产物留在客户端的忽略目录。

## 2026-11-28（Asia/Shanghai）SonnetDB #425 配置操作租约候选

- 提交前，四个改动的 C# 文件通过 `dotnet format style` 和 `dotnet format analyzers` 的 error 级别检查。`.gitattributes` 对 C# 指定 LF，当前 `.editorconfig` 的换行检查要求 CRLF。综合格式命令触发 ENDOFLINE 并达到输出上限，源码和暂存区保留 Git 规范化的 LF。

- 最终二进制的完整 25 项以 `--logger "trx;LogFileName=iotsharp-lease-official-final-serial.trx"` 和 `-- xUnit.ParallelizeTestCollections=false xUnit.MaxParallelThreads=1` 串行复跑，25/25 PASS，零失败零跳过。使用相同的正式包和固定镜像摘要。运行 PID 74156，约 84 秒，退出 0，Cordonix 回收后的任务进程数为 0。TRX SHA-256 为 `02719D07C835875D304A9066B9CF407717820B871D012E7473F7D452B5D804D2`。按回执逐一查询 `42df1113e439`、`59b6ff77559b`、`6577cd72132b`，均已回收。

- 专用工作树 `D:\GitHub\IoTSharp-issue-425-cross-instance-lease`，交付分支 `codex/issue-425-cross-instance-lease`，基线 `a8a26743a523405ca37d41df792931f37b11db26`。按 gitlink 恢复 JsonDB `38c0ff1dfac8be1164fe4ffe15259f36dd16bd0a`。已获授权提交、回复 SonnetDB #425 并推送交付分支。生产 provider 准入等待上游发布验收。
- 测试宿主启用的远程 SonnetDB 候选要求服务端确认 Serializable 事务会话，使用带 Gateway 参数的 `SELECT ... FOR UPDATE NOWAIT` 持行锁至事务结束，只将 `sql_lock_not_available` 映射为忙碌。继续要求条件写入得到准确影响行数，并以 Gateway 和本次租约 ID 条件释放。提交尝试发出后保留原异常，禁止重复尝试同一个句柄。生产 DI 仍拒绝 SonnetDB，嵌入式也继续拒绝。正式 5.2.0 的事务开始取消、提交异常与存储恢复仍有上游缺口。
- 七个 5.2.0 包都从 nuget.org 读取，nuspec 均绑定 `cbbe5ed2e64879ea6fb7650d1d7b3ff4eee2909d`，与测试使用的镜像 `iotsharp/sonnetdb@sha256:bc0c473ba905d60c7d4db4f0d48b53dccb0069f31884a3d1ccadb5a2cc5da449` 匹配。Release 测试输出的 EF、ADO DLL SHA-256 分别为 `153154647EB2DFB820D60DE8F031266E239C0E48E0637253D478B746159DBEF5`、`8B4EB16919591857B845D01477DFD9DB0D15AE210D89C50BCD832AD07A0906E5`。相关依赖及目标框架维持现有版本。
- 在工作树执行 `dotnet restore IoTSharp.Test/IoTSharp.Test.csproj --configfile IoTSharp.Test/obj/issue425-official/NuGet.config --packages IoTSharp.Test/obj/issue425-official/packages --disable-parallel -m:1 -nr:false`，隔离官方 SonnetDB 源，已知本地缓存只补其它包。Restore PASS，NuGet 审计报告既有依赖告警。完整构建 FAIL，ClientApp 的 npm build 返回 MSB3073。使用 `dotnet build IoTSharp.Test/IoTSharp.Test.csproj -c Release --no-restore --disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -p:StaticWebAssetsEnabled=false` 后端构建 PASS。首轮 62 个告警，隔离夹具后的最终增量构建 55 个告警，均为本轮未改动处，0 错误。
- 首轮以 `IOTSHARP_SONNETDB_LEASE_QUALIFICATION=1` 和 `SONNETDB_TEST_IMAGE` 固定镜像执行 `dotnet test IoTSharp.Test/IoTSharp.Test.csproj -c Release --no-build --no-restore --disable-build-servers -m:1 -nr:false --filter "FullyQualifiedName~ConfigurationOperationLeaseTests|FullyQualifiedName~AppWithSonnetDBTest" --logger "trx;LogFileName=iotsharp-lease-official.trx" --results-directory IoTSharp.Test/obj/issue425-official`。22 PASS、1 FAIL、0 跳过。5 个候选租约用例、SQLite 回归、原 SonnetDB 安全拒绝、EdgeRuntime 配置业务均 PASS。失败项为 `AppWithSonnetDBTest` 跨测试共享设备库的分页断言，租约用例移入专属容器后以相同命令复测，TRX 文件名改为 `iotsharp-lease-official-final.trx`，最终 24/24 PASS，零失败零跳过。6 个远程租约用例包含真实 HTTP 进入提交阶段时注入异常，500 返回后从独立 DbContext 确认旧配置版本、唯一 active assignment 和保留属性版本仍为 1，租约为空。
- 加入提交后的应用故障用例，最终后端构建 PASS。全组 25 项重跑到 300 秒时终止，TRX 未生成，结果 UNKNOWN。随后在同一最终二进制按 `FullyQualifiedName~CommitStageFailure_LeavesNoConfigurationVersionOrAssignment|FullyQualifiedName~CommittedBeforeHttpFailure_CanReconcileByCallerSourceId` 定向验证，两项均 PASS。第二项在数据库确认提交后使 HTTP 返回 500，新客户端使用原 `SourceId` 读回唯一配置版本，另一个 DbContext 确认唯一 active assignment 及空租约。SQL 会话的提交响应丢失由专门的传输探针验证。两组有效回执为 `iotsharp-lease-official-final.trx`（24/24）与 `iotsharp-lease-official-fault-pair-results.trx`（2/2）。
- 对账入口 `GET /api/Edge/{id}/CollectionConfigVersions?sourceId=...`。直接保存允许调用方在请求中填全局唯一 `SourceId` 并据此查找，但该字段可空可重用，API 不保证以它幂等，重复发送可能产生另一版本。模板与 Release 还可按请求中的 TaskId 或已知计划 ID 查询。直接保存和模板仍忽略保留属性 `AttributeLatest` 的逐键准备错误，该检查与五表故障验证分别记录。正式包跨真实 IoTSharp 进程故障验证和准入尚未完成。
- 构建均限制最多 2 个逻辑 CPU 与单 MSBuild 节点。Cordonix 已回收本轮任务进程。首轮容器 `183c9b859c80`、`c2cbf954ce3d` 与复测容器 `41892b6ad79a`、`c4b6a4f9bf27`、`e09290dc90dc`，以及故障用例容器 `a94b277c7d4f`、`1883dc165902` 已逐项查询确认不存在。25 项超时和故障定向测试的已记录进程也均已回收。CDX/TRX 回执和复现所需的隔离包目录保存在 `IoTSharp.Test/obj/issue425-official`。

## 2026-11-25（Asia/Shanghai）SonnetMQ 属性批处理与写入恢复

- 属性消费继续每条消息调用一次 `SaveChanges`，统一由 SonnetDB 服务端、ADO.NET 和 EF Core provider 协商有序事务 DML 批处理。现有公开包版本沿用配置。隔离候选联调通过，测试逐条核对两条 QoS 1 消息的入队和消费位点，并在确认后读取属性值。
- SonnetMQ 在存储明确拒绝且尚未写入时保留消费位点，以可取消的 1 至 30 秒退避重试。批次可能已有写入时，停止当前订阅以待核对。暂停状态保存在进程内，重启前先核实可能已写入的前缀。遵守死信写入成功后推进位点和正常批次成功后累计确认的既有流程。
- 工作树基线为 `master@8b96db8fe4f0d4bef3318eeade2257cf3a768a7b`，该提交包含消费开销优化与分段诊断。写入保护定向测试覆盖门禁退避、部分写入、批次回退、普通错误转死信及累计确认。候选镜像分别与既有服务端和支持稳定错误码的服务端完成本地配对启动。
- 194 已按现场回执切换到含写入门禁、时序封存与压缩和队列冷读修复的候选。最后记录的服务健康与属性消费已核验，遥测实时确认、积压和确认后业务字段仍为 UNKNOWN。详细发布及现场证据保存在本地 `output/release-194-sonnetmq-dml-batch-20261124/README.md`。
- 生产凭据轮换、MQTT 入队结果传播、真实规则负载以及历史死信的核对仍待专门处理。历史隔离联调已回收进程、容器及卷，工具审批拒绝递归删除的两处工作目录已在本地回执登记。

## 2026-10-17 SonnetDB Studio 配置与九模型演示更新

- SonnetDB 子模块已指向 `d8d83c5b`，其配置/Studio变更已推送到 `codex/online-demo-service-20261016`；IoTSharp 主仓仍保留本轮账号隔离、租户注册、SonnetDB 适配和对象路径改动。
- Studio 新增“设置 → 数据库参数”和管理员可见的“整个实例的配置”。启动参数只读展示并脱敏；数据库参数按现有数据库授权读取。普通 `demo@iotsharp.online` 不能读取实例配置或其它数据库。
- 观测页继续展示授权数据库的九模型目录、存储/WAL、自检和慢查询状态；设置、观测、工作台在 1440px/390px 浏览器复验通过。前端合同 469 项、SonnetDB 配置/认证/诊断测试 59 项通过。
- 演示主站已更新到 `/opt/iotsharp-releases/20261017-studio-config-v2/demo`。第一次发布因遗漏 `SONNETDB_WEB_BASE_PATH=/sonnetdb/` 仅保留为失败候选；v2 已用正确子路径重新构建。数据、账号、定时器和旧版本备份保留，公网浏览器与 API 权限复验通过。
- 九模型合成数据回执保留：时序 72、关系 6、文档 6、KV 6、全文查询 1、向量查询 3、对象 3、MQ 8、属性图 7 节点/6 边。合成向量仅用于演示，不代表模型质量评估。

## 2026-10-16 演示入口公开说明

两套演示首页发布到 `20261016-public-demo-access`，显示公共演示地址、账号和密码，并明确“正常注册账号可用于测试服务，账号、密码和业务数据均不参与演示重置，长期保留”。IoTSharp 中英文 README、SonnetDB 子模块及 canonical 仓的中英文 README 同步补充，旧 `host.iotsharp.net` 链接已替换。本轮仅调整前端展示和文档，不修改后端账号重置逻辑；SonnetDB 演示密码已通过产品 API 恢复并验证。独立官网源码已准备，但门面机连接超时尚未上线；仓库文件仍未提交推送。

## 2026-10-16 续接：Online 演示与持久 SaaS（本轮已上线验收）

本轮用户已授权将 `111.228.23.26 / iotsharp.online` 用作 IoTSharp 与 SonnetDB 演示、注册和对接服务，采用最新 SonnetDB；两个产品的 `demo@iotsharp.online` 每半小时只恢复用户名和密码，管理员 `admin@iotsharp.online` 与其它用户不参与周期重置。具体密码只保存在本机 DPAPI 凭据文件，不能进入文档。

当前进度、真实现场变化与未完成验收见 [Online 迁移记录](Deployments/iotsharp_online/README.md)。本仓开始时干净；`D:\source\SonnetDB` 的大量外部脏改动保持不动。本轮仅更新本仓 SonnetDB 子模块和自有改动，并在 `D:\OpenSource\IoTSharp.Platform` 维护原生部署脚本。已有专用 SSH 密钥与 `iotsharp-online` 别名；不要再要求用户重复提供登录入口。

当前服务已在 `20261016-online-67a5c8c8-r2` 上线；四个账号浏览器登录、注册隔离、实际遥测/MQ/对象读写、演示密码恢复及重启保留通过。16:30 定时执行与管理员/注册用户密码不变已有现场证据。最终状态、源码未提交边界、备份及降级限制见 [发布回执](Deployments/iotsharp_online/deployment-receipt.md)；不提升 O1→O5 现场状态。

日期：2026-10-14，Asia/Shanghai。

## 本次范围与起点

- 用户要求把 Ontology Engineering 应用规划纳入 IoTSharp 路线图，并提交、推送。
- 起点为 `master` / `bbc7e6a8f3c1dce54a92af66b8955b7b1d29d4e0`；开始时工作区与暂存区干净，已独立查询 `origin/master`，远端 SHA 与起点相同。
- 开始时仓库缺少根 `HANDOFF.md`，本文件补充本次文档任务的交接，不替代 `ROADMAP.md` 的唯一计划职责。
- 当前授权范围是路线规划与对应文档提交；应用实现、生产访问、数据导入、部署和模型训练未在本次执行。

## 当前进展

- 已核对领域边界、设备监测专项、O1→O5 生产启用顺序和 AI 跨仓分工。
- 已登记应用轨道 K 和 #180~#185：本体定义、版本化映射、Sezika 类型化适配、审核入库、追溯查询与独立评测；首个试点为设备—告警—维修工单，所有实现项保持待开始。
- 已同步中英文 README 的规划入口及 CHANGELOG 的文档变更记录。
- 本次归属文件限定为 `ROADMAP.md`、`README.md`、`README.zh.md`、`CHANGELOG.md`、`HANDOFF.md`；不修改源码、子模块和现有生产状态。

## 验证与后续

- 文档差异、唯一锚点、README 链接、#180~#185 唯一编号与待开始状态、UTF-8 内容检查通过；提交前复核最终暂存树并执行 `git diff --cached --check`。
- 编译、测试、模型推理、领域质量、现场及部署验收：`NOT_RUN`，本次没有对应实现变更。
- Git 交付分支为 `master`，提交消息为 `docs: plan ontology engineering application with Sezika`，目标为 `origin/master`；准确提交和远端同步结果由本次 Git 执行回执及独立 `git ls-remote` 核验，不以规划文档代替远端证据。
- 当前生产主线仍从 O1 业务盘点与评审继续，后续依次遵守 O2→O3→O4→O5；规划记录不提升任何生产或模型能力的完成状态。
- 下一应用工作从 #180 开始：选择并确认业务范围、列出待回答问题、盘点术语/关系、建立有来源的人工金标；#181~#185 按路线依赖接续。
- 本任务没有启动服务、训练、下载或后台作业，没有留下任务临时文件；有界远端 Git 查询已退出，直接子进程检查为 0，后续 Git 操作也须使用有界等待并核对退出与回收结果。
