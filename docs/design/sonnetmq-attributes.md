# SonnetMQ 属性批处理与设备差量上报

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

事务创建阶段只对明确的 `transaction_limit` 准入拒绝使用原有有界重试。集合更新行数不符会中止并回滚事务。写入或提交结果未知时禁止拆批重发，保留消费位点并核验。可串行化读集按表版本验证，同时写入同一属性表时可能出现冲突。启用前应在实际客户端、服务端组合中核实隔离支持和冲突率。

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

对比时记录每批设备数、字段量、值变化率、事务内请求数、提交耗时、消费组位点差和最终逐键回读结果。定向测试见[嵌入库属性测试](../../IoTSharp.Test/Persistence/SonnetDB/SonnetDbAttributeLatestTests.cs)和[差量状态机测试](../../IoTSharp.Test/Transport/Mqtt/AttributeDeltaReporterTests.cs)。回环服务端测试入口见[摄取合同](../../IoTSharp.SonnetDB.ContractTests/SonnetDbIngestionContractTests.cs)。这些测试不替代实机吞吐、长稳或恢复验收。
