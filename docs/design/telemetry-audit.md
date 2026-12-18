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

命令只发送只读的 stats、browse 和固定 SELECT 请求。单次 HTTP 超时 12 秒，响应上限 16 MiB，单条载荷上限 1 MiB，总时限 90 秒。库名、字段名和测量前缀只允许字母、数字、下划线和连字符。使用其他字段名、缺少原始 ts、数据不连续、响应截断或位点变化时不能确认。程序遇到重定向即停止。

结果只包含汇总。`matchedPrefix` 表示从起点连续匹配的数量，`firstUnverifiedOffset` 表示第一个未核实位置。UNKNOWN 可能由缺少权限、连接失败、格式不兼容或核验时限耗尽引起。核验前后检查消费组，但各次读取没有共享事务快照。

退出码 2 表示参数错误，1 表示核验失败、不完整或当前有规则绑定，0 表示所选范围全部匹配、消费位点未变且查询未发现当前遥测规则绑定。所有结果的历史规则副作用均为 UNKNOWN。即使退出码为 0，也需要单独核查历史规则变更、缓存和外部调用记录。本命令不授权重放、跳过数据或设置启动对账区间。
