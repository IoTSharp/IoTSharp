# 独立核验未确认遥测

在运维终端注入专用的 SonnetDB 远程只读凭据，限定在目标实例和已获授权的库。该命令需要读取队列消息、设备规则绑定和时序字段，适用于可审计的实例运维，不提供租户 API。禁止复用写入账号。程序不会加载应用配置、构建宿主、建库建表、登记消费组、拉取消费、执行规则或提交位点。

| 环境变量 | 取值 |
| --- | --- |
| `IOTSHARP_AUDIT_ENDPOINT` | 单一实例的 HTTPS 根地址。HTTP 仅允许回环地址，不接受 URL 中的凭据、路径和查询串 |
| `IOTSHARP_AUDIT_GROUP` | 主遥测已登记的消费组，区分大小写 |
| `IOTSHARP_AUDIT_MQ_DATABASE` | 消息库 |
| `IOTSHARP_AUDIT_TS_DATABASE` | 时序库 |
| `IOTSHARP_AUDIT_CONTROL_DATABASE` | 业务关系库 |
| `IOTSHARP_AUDIT_TOKEN` | 只读 Bearer 令牌。也可以单独使用 `IOTSHARP_AUDIT_USER` 和 `IOTSHARP_AUDIT_PASSWORD` |
| `IOTSHARP_AUDIT_MEASUREMENT_PREFIX` | 可选，缺省 TelemetryData |
| `IOTSHARP_AUDIT_DATA_PARTITIONS` | 目标布局的分区数，允许 1、2、4、8。若同时注入了宿主的 `SonnetMQ__DataPartitions`，两者必须一致 |
| `IOTSHARP_AUDIT_PARTITION_INDEX` | 多分区必填，从 0 开始且小于分区数。单主题必须省略 |

## 选择单个分区

两个审计入口共用[生产端分区规则](../../IoTSharp.EventBus.SonnetMQ/SonnetMqPartitionLayout.cs)。单独启动的工具不会读宿主配置文件。先从部署清单核实当前分区数，显式提供审计布局或宿主的环境变量。两者都未提供时沿用单主题。输出的 `topic`、`dataPartitions` 和 `partitionIndex` 仅标识本次检查的一个主题。单主题结果不能证明其他分区已追平。

例如要核验八分区布局中的第 4 号分区，给当前审计进程提供以下环境变量。

```text
IOTSHARP_AUDIT_DATA_PARTITIONS=8
IOTSHARP_AUDIT_PARTITION_INDEX=4
```

此时目标主题是 `iotsharp.services.datastream.telemetrydata.p08.04`。统计、浏览、摄取键和逐点核验都使用此主题，设备哈希必须落入所选分区。对全部分区逐一取样时要为各自记录下一消费位点与时间。不允许把不同分区的相同位点视为同一条消息。

布局冲突、分区缺失或越界时，在网络访问前返回退出码 2。多分区同时携带 `IOTSHARP_NO_RULE_REVIEW`、`SonnetMQ__TelemetryReconcileStartOffset` 或 `SonnetMQ__TelemetryPreviewOffset` 也会被拒绝。既有单主题审批、启动对账和预览参数不能套用于分区。审计结果只供核对，不授予移动位点的权限。

## 独立遥测核验

只查询主队列时设置端点、消费组、消息库和只读认证即可。该模式只读一次 stats，无需时序库和业务库权限，不浏览消息体。若消费组缺失、位点早于保留范围或超出生产端，命令返回非零并省略积压量。

```text
dotnet IoTSharp.dll --audit-telemetry stats
```

`nextOffset` 是下一条生产位点，`consumerOffset` 是下一条待读位点，`backlog` 为两者之差。分时采样可判断位点是否推进。位点推进可能包含死信和对账，需要同时看正常完成量。

逐条核验时用现场读回的待读位点。下面以历史位点和单条样本为例，命令中的两个数字分别是该位点与待核窗口长度。长度必须在 1 至 1000 之间。先核对单条，再检查经独立证据确定的完整窗口。不要把样本成功当作窗口长度证据。

```text
dotnet IoTSharp.dll --audit-telemetry 1415517483 1
```

追加 `--check-suffix` 时，首个不匹配点到区间末尾按原设备、原始毫秒和原队列摄取键继续查询。`suffixChecked` 表示后缀已检查条数，`suffixPresent` 表示命中摄取键的消息数，`firstStoredInSuffix` 给出首次命中的位点。只有 `stage=complete` 且检查数覆盖整个后缀时才可解释结果。后缀命中不会放宽连续前缀的确认条件，遇到缺口必须先核清非连续写入。该查询不覆盖其他时间戳。

同设备同一毫秒的多次写入会被 SQL 时间轴合并。`missing` 和 `different` 分别列出未找到键和已找到但内容不符的前 32 个批内下标，从 0 开始。`suffixSameMillisecond` 统计缺键且批内有相同设备、相同毫秒的后续消息数量。此现象本身不能作为重写或跳过的依据。

追加 `--physical` 时，先使用具有数据库读权限的 `points-at` 接口核验所有同毫秒组，再对其余单条执行 SQL 核验。按队列顺序比对每个摄取键及各字段出现的次数、类型、顺序和值。稀疏字段只比较包含该字段的消息。任一组多点、缺点、乱序、超预算或接口不可用，均不能通过。该模式同时包含后缀检查。

启动对账遇到同毫秒组也会执行上述物理点核验，仅适用于支持 `points-at` 的远程服务端及 Bearer 连接。单组最多 128 条，字段含摄取键最多 512 个。旧版服务端继续支持无同毫秒组的核验。未确认区间必须覆盖完整的同毫秒组，避免把组边界处的消息误判为缺失。

窗口核验使用只读的 stats、browse、固定 SELECT 和 DESCRIBE MEASUREMENT 请求，物理核验还使用 points-at。每台设备读取一次列定义，按[遥测字段规则](sonnetmq-ingestion.md#sonnetdb-遥测字段)核对实际存储列，忽略缺失指标。全空消息仍要核实原设备、毫秒和摄取键，同毫秒全空组仍须逐项匹配摄取键的数量和顺序。列定义超过 4096 行、无法读取或目标列不明确时停止确认。仅查积压的 stats 模式不访问列定义。

单次 HTTP 超时 12 秒，响应上限 16 MiB，单条载荷上限 1 MiB，总时限 90 秒。库名、字段名和测量前缀只允许字母、数字、下划线和连字符。使用其他字段名、缺少原始 ts、数据不连续、响应截断或位点变化时不能确认。程序遇到重定向即停止。

结果只包含汇总。`matchedPrefix` 表示从起点连续匹配的数量，`firstUnverifiedOffset` 表示第一个未核实位置。UNKNOWN 可能由缺少权限、连接失败、格式不兼容或核验时限耗尽引起。核验前后检查消费组，但各次读取没有共享事务快照。

退出码 2 表示参数错误，1 表示核验失败、不完整或当前有规则绑定，0 表示所选范围全部匹配、消费位点未变且查询未发现当前遥测规则绑定。所有结果的历史规则副作用均为 UNKNOWN。即使退出码为 0，也需要单独核查历史规则变更、缓存和外部调用记录。本命令不授权重放、跳过数据或设置启动对账区间。

## 原生收件箱抽查

[InboxAudit](../../tools/IoTSharp.InboxAudit/Program.cs) 另用受控环境提供的 `ConnectionStrings__EventBusMQ` 和 `ConnectionStrings__TelemetryStorage`，仅检查原 `iotsharp` 组。它读取指定分区的活动批次、该分区已推进的位点、原批次回执和物理点，不能使用上文独立遥测核验的只读凭据替代需要权限的收件箱连接。收件箱的 `read` 可能触发服务端按既有控制记录补齐归档，工具不会提交消费确认。

```text
dotnet IoTSharp.InboxAudit.dll 1
```

参数为从同一批次中检查的设备毫秒组数，允许 1 至 640。抽不到活动批次、来源设备分区不符、消费位点尚未越过该批、原始回执或物理字段不符时均无法通过。空闲主题也可能没有可抽查的批次。以[审计测试](../../IoTSharp.Test/Persistence/SonnetDB/SonnetDbTelemetryAuditTests.cs)核对分区选择、消息路由与旧审批拒绝，以[分区测试](../../IoTSharp.Test/Persistence/SonnetDB/SonnetMqPartitionTests.cs)核对固定路由向量和订阅清单。
