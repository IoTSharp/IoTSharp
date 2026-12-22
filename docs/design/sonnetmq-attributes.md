# SonnetMQ 属性批处理与设备差量上报

## 只写入发生变化的设备属性

此模式适用于一个 IoTSharp 进程独占消费的 SonnetMQ 客户端属性。上报端仍可发送完整快照。先按批核实设备、租户和属性规则，再按租户、设备与区分大小写的键比较类型和值。首次读取或值发生变化时读取当前持久化属性。全部命中且相同时不读属性表，不创建属性 SQL 写事务。设备归属和规则判定仍然执行。有规则的消息继续按原顺序传递完整输入。设备连接、活动状态和控制面保留字段不进入客户端快照。

| 选项 | 含义 |
| --- | --- |
| `SonnetMQ:AttributeDeltaCacheEnabled` | 缺省关闭，开启时需要 SonnetDB、SonnetMQ 和持久目录。不能同时开启 AttributeWatermarkBatchEnabled。 |
| `SonnetMQ:AttributeObservationPath` | 本节点对当前数据库和消费组独占的持久目录，必须是绝对路径。容器重建时重新挂载同一目录，不能使用容器可写层。 |
| `SonnetMQ:AttributeCacheMaxKeys` | 默认 524,288 个属性键。按设备淘汰，另有内存估算上限。 |
| `SonnetMQ:AttributeNativeUpsert` | 缺省关闭，走已有 EF 批量 DML。开启前必须验证数据库的复合主键批量路径。 |

属性表的 DateTime 在该模式下记录该值最近写入时间。未变化的上报不会刷新它。独立目录保存设备及属性键对应的较新上报时间，文件中不保存属性值。程序重启和缓存淘汰后用持久化时间与属性行时间较大的一方判断旧消息。部分上报只推进出现过的键。同时间戳按原消费顺序。内存快照仅在存储成功并保存本次时间后生效。无法核实结果时保留原位点。

同进程的普通 EF 属性写入会使对应键失效。其他进程或绕过 EF 的直接写入无法立即通知本机，快照最长五分钟重新核实，变化候选仍会重新读取数据。多个写入端共享同一设备属性时，不要把该模式当作跨节点一致性缓存。旧版回退前先停发、排空并核实更晚的本地时间已经与后续数据衔接，保全该目录和数据库快照。不得丢弃时间文件后直接重放旧数据。

指标 `attribute.cache` 的 hit、miss、written 按键计数，written 是已实际插入或更新的属性数。确认进度仍从原消费组位点读取。现有属性值无变化不代表设备没上报，心跳和连接状态分别观察。

## 原有逐键时间更新模式

2026-12-23 现场回读中观察到两种不同的拒绝。连接高峰时已结束的事务仍占用保留额度，虽只有 0 至 1 个活动事务，保留计数已到 8,192。SonnetMQ 连接、断开和活动事件写入状态属性时也按现有的事务创建策略处理明确的 503 `transaction_limit`，不重新发起规则或重新生成事件时间。已发送写入结果不明时保留位点核验。该改动不能补证历史日志中的状态更新结果。

另一种拒绝发生在可串行化事务提交时。预读后同一表有其他事务提交，服务端可能给出 400 `table_serialization_conflict`。单机串行压测没有覆盖这一竞争场景。现场对照先保留每批 8 台、每条命令最多 128 项，并关闭集合水位。2026-12-23 01:31:46 至 01:38:23，原消费组遥测确认约 5,423 条/秒，属性约 37.1 条/秒。这是短窗口的生产对照，不能用来推断所有流量时段。

服务器端按键保留最新属性和上报时间。设备端可以独立选择是否只发送变化项。两项优化均需显式启用，不改变已有 MQTT 上报格式。历史遥测、告警、命令回执及需要逐条触发规则的业务消息保持原有处理方式。

## 服务器配置

以下是用于隔离对照的示例，适用于使用 SonnetDB 主数据库和 SonnetMQ 的应用。先保留原配置记录基准，再单独改变一项。

```json
{
  "SonnetMQ": {
    "CheckEmptyRulesByBatch": true,
    "AttributeWriteBatchSize": 8,
    "AttributeDmlBatchSize": 128,
    "AttributeWatermarkBatchEnabled": true
  }
}
```

| 选项 | 行为 |
| --- | --- |
| `CheckEmptyRulesByBatch` | 使用内置规则处理器，核实属性规则的缓存和数据库绑定。当前内置预查依赖 SonnetDB 缓存。核验不完整、绑定存在或使用自定义处理器时逐条分发。 |
| `AttributeWriteBatchSize` | 0 和 1 使用逐条路径。2 至 16 限制每个小批的消息数。仅处理同租户、不同设备、有明确时间戳、每条 1 至 64 个字段、合计不超过 256 KiB 的连续前缀。 |
| `AttributeDmlBatchSize` | 独立属性上下文每批最多合并 64、128 或 256 条 DML。显式配置的主上下文批量大小优先。该选项不改变其他业务的上下文。未指定且未启用水位更新时，生产宿主沿用原注册。 |
| `AttributeWatermarkBatchEnabled` | 默认关闭。启用后对合格小批使用可串行化事务。未显式指定 DML 大小时，专用上下文采用 64。 |

## 保存和失败边界

每批仍核实设备、租户和规则，保留受保护配置键权限。启用集合更新后，预读和写入使用同一个可串行化事务。先前的设备归属及规则预查仍遵循应用原有行为。字段处理如下。

- 新键写入来源、值、类型及原始时间。旧消息可以补齐缺失键。
- 已有键按 UTC 比较。迟到消息跳过该键，同一时间戳依消费顺序接受值或类型变化。
- 已有值经原有字段转换后比较类型和值。相同来源、同值且时间更新的键使用一条参数化 UPDATE，按设备指定各自的时间并分别限定键集合。其他变化仍由 EF 保存。部分上报不会刷新未出现的键。
- 现有 `DateTime` 保留逐键上报时间。集合更新减少重复 DML 和请求次数，数据库仍会持久化这些行的时间。该路径没有新增独立的最后变化时间列。

事务创建阶段只对明确的 `transaction_limit` 准入拒绝使用原有有界重试。集合更新行数不符会中止并回滚事务。写入或提交结果未知时禁止拆批重发，保留消费位点并核验。

可串行化读集按表版本验证，其他设备写入同一张 `DataStorage` 表也可能导致提交冲突。仅显式水位事务提交直接收到 SonnetDB 的 HTTP 400 `table_serialization_conflict` 时，引擎在持久化前判定整批回滚。应用释放原事务、作用域和跟踪实体，再用新作用域核实设备、租户和规则，重新读取每个键的最新时间，按原顺序使用普通 EF 批量路径一次。若本批已不满足合并条件，恢复原逐条处理。两次尝试共用 150 秒预算。取消、错误消息文本、包装异常、其他状态码及未知提交均不会触发该回退。

同一个 SonnetDB 属性服务实例连续发生两次上述提交冲突后，接下来 30 秒使用普通批量保存，随后自动尝试恢复。退避不会暂停消费或改变其他数据库提供程序的配置。若同表持续高并发，先比较关闭水位更新与启用后的总确认率、冲突率和延迟，再决定是否启用。当前 SonnetDB 轻事务支持 ReadCommitted 和 Serializable。集合预读和条件写入继续使用 Serializable。

必要时先核对未决事务和原消费位点，关闭 `AttributeWatermarkBatchEnabled`，移除 `AttributeDmlBatchSize`，按原配置重新启动宿主。该调整不需要数据库迁移、清队列或移动原消费位点。更多约束见[消费与恢复说明](sonnetmq-ingestion.md)。

## MQTT 设备差量上报

使用包含此功能的 [C# MQTT SDK](../../IoTSharp.SDKs/IoTSharp.Sdk.MQTT/MQTTClient.cs)。每台设备创建一个上报器，保持该实例并串行传入完整的当前快照。示例中的 `client` 为已连接的 `MQTTClient`，`token` 为调用方的取消令牌。

```csharp
var reporter = client.CreateAttributeDeltaReporter(TimeSpan.FromMinutes(15));
await reporter.ReportAsync(new { Model = "Meter", Revision = 1 }, token);
await reporter.ReportAsync(new { Model = "Meter", Revision = 2 }, token);
await reporter.ReportAsync(new { Model = "Meter", Revision = 2 }, token);
```

在持续连接、两次调用未跨过全量周期时，第一条发送完整对象，第二条只发送 `{"Revision":2}`，第三条不发包。返回结果分别为 `Full`、`Delta` 和 `Unchanged`。网关子设备可向工厂方法传入第二个参数，例如 `"Meter-A"`，使用 `devices/Meter-A/attributes`，保留设备名和字段名大小写。

上报器按顶层字段的 JSON 表示比较，嵌套对象和数组整体上报。未提供的键与 null 均不能用于删除服务器属性。完整快照最大 1 MiB、最多 1,024 个顶层键，不允许重复键或空对象。并发调用同一个上报器会被拒绝。

发布使用 QoS 1。只有当前连接确认发布后才记住本次快照，传输确认不能证明消费、规则执行或数据库提交。发布失败、取消后结果未知、重连或进程重启时，下一次上报恢复全量。周期校准在下一次调用时检查，没有后台定时器。外部配置变化后可传入 `forceFull: true` 主动校准。

不发包会同时减少设备活动通知、属性更新时间刷新和规则输入。请为心跳安排独立上报，需逐次处理的属性继续使用 `UploadAttributeAsync`。恢复旧方法时先发送一次完整快照，避免两种方法交替使用同一比较基线。

## 观测与回归

在 `IoTSharp.SonnetMQ.Processing` 中，`attribute.fields` 按 `outcome` 记录 `inserted`、`changed`、`unchanged`、`older` 四类成功保存后的决定。`attribute.watermark.fields` 仅统计集合更新成功的行，属于 `unchanged` 子集。字段数和命令数都不能作为消费确认数。

`attribute.watermark.batches` 记录水位事务的 `committed`、明确回滚的 `conflict`，以及冲突后重读并成功普通保存的 `fallback` 和退避期内成功普通保存的 `bypass`。同一批可以同时计入 `conflict` 和 `fallback`，不能相加作为已确认批次。若重查后不再符合小批条件，将改走原有逐条路径。

对比时记录每批设备数、字段量、值变化率、事务内请求数、提交耗时、消费组位点差和最终逐键回读结果。定向测试见[嵌入库属性测试](../../IoTSharp.Test/Persistence/SonnetDB/SonnetDbAttributeLatestTests.cs)和[差量状态机测试](../../IoTSharp.Test/Transport/Mqtt/AttributeDeltaReporterTests.cs)。回环服务端测试入口见[摄取合同](../../IoTSharp.SonnetDB.ContractTests/SonnetDbIngestionContractTests.cs)。这些测试不替代实机吞吐、长稳或恢复验收。
