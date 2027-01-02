# Changelog

All notable changes to this repository will be documented in this file.

This project follows a lightweight Keep a Changelog style. Version numbers in the application currently indicate `3.5.0`; earlier historical releases have not yet been fully backfilled into this file.

## [Unreleased]

### Added

- Collection Template 新增 `/api/CollectionTemplates/{id}/Compatibility` 能力兼容性预检，发布配置前核对 `collection-config-v1`、`edge-task-v1`、协议、点位源类型、转换和上报触发器能力。缺少能力快照保持未知警告，明确不兼容会阻止创建新的配置版本和发布任务。
- 通过 `Client/` Git 子模块接入 IoTSharp 独立客户端仓库，并登记 Windows、macOS、iPhone、Android 和微信小程序交付路线。
- 在官方演示首页和中英文 README 展示公开演示地址、账号及密码，并明确正常注册账号可用于测试服务、账号和业务数据不参与演示重置且长期保留。

- 增加受保护的 Online 演示账号维护命令，绑定用户 ID 和演示租户，只恢复指定演示凭据；IoTSharp Online 与 SonnetDB 最新主干客户端完成同版本部署及公开注册/数据保留验收。
- 升级 SonnetDB 子模块到 `67a5c8c8`，下推遥测最新值与对齐时间桶的多字段聚合；公开用户管理补充租户范围与系统管理员保护，文件接口按客户前缀隔离并修复下载流提前关闭，修正 MCP 单属性查询丢失授权范围。

- Documented the planned Ontology Engineering application track (#180-#185), covering equipment, alarms, maintenance records, optional Sezika decision integration, review, provenance, and separate acceptance gates. Runtime implementation and domain validation remain pending.
- Docker Desktop extension skeleton and local SQLite demo flow.
- OpenClaw-oriented SQLite setup runbook and reusable prompt text.
- Custom Docusaurus theme wrappers for the docs landing page, blog list page, blog post page, and doc detail headers.
- Windows installer work for database-aware setup flow and service registration foundations.
- `IoTSharp.Agent` project for tray-style desktop integration work.
- `collection-config-v1` now carries Product Collection Template source metadata so edge runtimes can trace generated collection configurations back to Product templates.
- Platform-side collection configuration version snapshots with `CollectionConfigVersions`, version query APIs, and active assignment linkage for M4 #040.
- Edge/Gateway target collection configuration pull result with assignment, version ID, configuration hash, and `LastPulledAt` tracking for M4 #042.
- Configuration execution receipts for M4 #043 now validate reported version/hash and update assignment execution/applied state.
- Collection version status display for M4 #044 now exposes current/target versions, difference summary, and recent publish result in Edge APIs and console views.
- EdgeTask failure retry and audit support for M4 #045, including `POST /api/EdgeTask/{taskId}/Retry`, `GET /api/EdgeTask/{taskId}/Audit`, terminal receipt audit logs, and task timeline audit events.
- Minimal software package publication for M4 #046 with `ReleasePackage`, multi-provider `ReleasePackages` migrations, upload/download APIs, `SoftwareUpdate` EdgeTask dispatch, checksum-bound receipts, and `release-package-v1` contract artifacts.
- IoTEdge-side M4 #047/#048 execution support is now aligned with platform contracts: `SoftwareUpdate` tasks download, verify, stage, switch and receipt package results, while upload channels can buffer failed collection uploads locally and replay them after connectivity recovers.
- Release Center platform first version for M5 #050-#055 with `ReleasePlan`, `ReleaseTask`, `ReleaseReceipt`, multi-provider migrations, `/api/ReleaseCenter/Plans` APIs, Gateway/EdgeNode runtime software rollout, gray batches, confirmation, pause/resume, rollback tasks, receipt projection, and audit logging.
- Device script and firmware OTA execution-end contract groundwork for M5 #056/#057 with `DeviceScriptOta` and `FirmwareOta` EdgeTask types, `Device` task targets, AssetScope/DeviceScope expansion into per-device release tasks, checksum-bound package receipts, and EdgeTask/ReleasePackage contract samples for IoTEmbedded alignment.
- M5 #056 device script OTA now validates successful execution receipts against task-declared `scriptCrc32` and covers DeviceScope delivery through a Gateway channel to the child Device runtime target.
- M5 #057 firmware OTA now validates bootloader acceptance and rollback readiness/confirmation in successful `FirmwareOta` receipts, including Gateway-channel DeviceScope rollout and rollback plan coverage.
- #072 cloud-edge same-base reference deployment with `Deployments/cloud_edge_sonnetdb`, Docusaurus/static docs, SonnetDB cloud/edge compose templates, contract-boundary guidance, validation, and rollback notes.
- #09A CoAP performance and load-test tooling with `tools/IoTSharp.Benchmarks`, BenchmarkDotNet coverage for path matching and payload parsing, plus a real UDP CoAP load runner.
- #09B CoAP documentation closure with platform access instructions, old/new path differences, component consumption/version notes, rollback paths, and operations configuration kept in IoTSharp docs.
- Added the health-observation-v1 contract with source, semantic point, timing, quality, expiry, mapping metadata, JSON Schema, and contract tests for roadmap #111.
- Added the read-only device health workspace for roadmap #112. It reads customer-scoped devices and EdgeNode snapshots through the management GraphQL contract, supports Asset filtering, stable gateway links, alert summaries, and explicit unknown states.
- Added execution receipt visibility and guarded retry handling to the Release Center plan detail for roadmap #140.
- Added Release Center batch observation snapshots and console rendering for pending, active, successful, failed, dispatched, terminal, and latest-receipt states.
- Added O1/O2 correctness gates for Asset-to-Device bindings, expired EdgeNode heartbeats, health observation source identity, and cached online-count freshness.
- Added the O2 HealthProbe control-plane slice with scoped create/list APIs, bounded diagnostic parameters, edge-task-v1 runtime pull and token-authenticated receipt flow, SQLite integration coverage, audit linkage, task-level health-observation-v1 result readback, runtime-instance rebinding checks, and cross-provider migration guards.
- O3 configuration publication now verifies an explicitly requested runtimeType and instanceId against the latest registered EdgeNode instance before creating a configuration version, assignment, or ConfigPullRequest task.

### Changed

- 重新梳理根路线图与详细路线图，区分平台基线、跨仓验证、真实运行时和现场证据；将 M5 收束为 Release Center 控制面/API 基线，并把 RuleChain M6 拆为 O4 之后的 M6-A 至 M6-E，明确实时规则与长周期发布边界。
- SonnetDB 改为消费正式 `5.0.0` NuGet 包和 `iotsharp/sonnetdb:5.0.0` 镜像，移除源码子模块和构建依赖；保留自有 Provider、缓存、SonnetMQ、MQTT 路由、CoAP 和容器测试能力，统一 EF Core `10.0.14` 依赖下限。
- 修正 CI 的 `.slnx`、JsonDB 项目路径和子模块初始化，测试夹具默认使用 SonnetDB 发布镜像。
- CoAP.NET `3.0.1` 和 MQTTnet.AspNetCore.Routing `5.3.1` 已发布到 NuGet.org，并完成独立公开包消费验证；CoAP 配置、UDP/DTLS 和查询辅助能力继续由组件提供。

- Reworked the documentation site information architecture, homepage, blog presentation, and doc detail layout.
- Updated the dashboard device summary to describe activity snapshots and preserve unknown values instead of deriving offline counts from incomplete activity data.
- Renamed `setup` user-facing flows and docs toward `installer`.
- Standardized release-oriented GitHub workflows around tag-based artifacts, packages, and Docker image publication.
- Updated frontend branding from template-origin wording to `IoTSharp`.
- Changed the frontend local development default port to `27915`.
- Improved GitHub Pages workflow and upgraded Docusaurus to the current 3.x line used in the repository.
- Closed the M3 Collection Template milestone after IoTEdge execution-chain validation for template-generated runtime configurations.
- Closed the M4 platform milestone in the roadmap and moved M5 into active execution with Device script and firmware OTA remaining as follow-up execution-end work.
- Closed the SonnetDB single-dependency narrative track after adding the cloud-edge same-base reference deployment.
- Optimized CoAP business payload parsing to consume UTF-8 payload bytes directly and use source-generated metadata for alarm payloads.
- Closed #09B by documenting that legacy CoAP short paths are incompatible, MQTT is outside this CoAP route track, and CoAP.NET package/version/rollback details live in IoTSharp CoAP access docs.
- Closed #09C CoAP operations/security hardening with configurable listen boundaries, explicit DTLS PSK enablement, default `5684/udp` exposure removal, unified unauthorized token handling, host logging integration, and startup/port-conflict/security mapping regression coverage.
- Closed #09D CoAP dependency/version alignment by removing the unused stale `IoTSharp.CoAP.NET` 2.0.8 central package version and documenting the 3.0.0 fork consumption, NuGet release, and rollback paths.

### Fixed

- 修复租户和客户详情、修改接口的跨租户越权：按 JWT 声明与持久化归属校验访问范围，修改仅复制允许的资料字段，不接受客户端覆盖租户关系、删除状态和关联配置。

- Fixed SonnetDB remote telemetry writes repeatedly failing when the frame transport reports a missing measurement as an in-band `200 OK` SQL error; IoTSharp now recognizes the condition and creates the measurement before retrying.
- Fixed the device inactivity job repeatedly publishing and logging the same offline transition, while replacing its per-device queries with a bounded projection and conditional state update.
- Replaced the placeholder liveness response with real liveness and dependency readiness checks, and kept container restart health independent from temporary database outages.
- Protected Product, Asset, and Blob management APIs by default, restricted cross-origin access to configured origins, and disabled Swagger by default in Production.
- Stabilized CodeQL configuration by removing fragile autobuild assumptions for the mixed .NET and frontend repository layout.
- Removed obsolete AppVeyor references from repository documentation.
- Adjusted data provider configuration so pending EF model changes do not crash startup in SQLite demo/bootstrap scenarios.
- Improved Docker Desktop extension local build validation behavior for non-Marketplace development flows.
- Preserved database-generated keys for ASP.NET Identity role and user claims in fresh SonnetDB installations.
- Added a configurable dual-stack MQTT bind address while preserving the existing all-interface default and disabling IPv6 when an IPv4-specific address is selected.
- Fixed SonnetMQ consumer failure handling: restored IoTSharp-owned retry/`.errors` dead-letter behavior, separated explicit rejection, partial writes, and rule-stage rejection, and parked partial telemetry in `.recovery` for ingestion-key replay.
- Fixed customer-scoped dashboard alarm counts while preserving the original six-parameter `GetKanBanCacheAsync` CLR overload and internal `HomeKanbanDto` setters for compatibility.
- Fixed Asset relation reads and writes to exclude deleted or out-of-scope Devices, and derive an expired EdgeNode runtime status from the Gateway heartbeat timeout.
- Fixed dashboard online snapshot freshness so cache hits use their recorded read time and report `fresh`, `stale`, or `unknown` explicitly.

## [3.5.0] - 2026-03-20

### Added

- SQLite-first installer and AI-assisted onboarding documentation.
- Docker Desktop extension support for local trial experiences.
- Richer documentation site visuals and GitHub Pages deployment pipeline.
- Release packaging workflows for binaries, NuGet packages, and Docker images triggered by tags.
- Windows installer and desktop agent project foundations.

### Changed

- Frontend application identity, layout language, and documentation branding were aligned to `IoTSharp`.
- Installer experience and naming were updated to better match first-run initialization.
- Repository documentation was reorganized around product navigation, deployment, and operations.

### Fixed

- Login slide captcha was enforced as a real server-side flow.
- CI workflow versions and action references were refreshed across the repository.

## Historical Note

Older releases exist in Git history and GitHub Releases, but they have not yet been fully normalized into this changelog. Future updates should extend this file forward from the current documented baseline.
