# SonnetMQ 摄取回环基准

用独立回环实例比较同一类消息在不同配置下的提交与确认成本。客户端走 IoTSharp 的订阅处理器，服务端使用本机 SonnetDB 源码。每个用例使用空库、随机临时凭据、固定业务时间和合成设备。采样结果只适用于本次运行机器、负载和版本。

## 运行

在 IoTSharp 根目录使用 .NET 10 客户端和 .NET 11 联调宿主。联调工程从 `D:\source\SonnetDB` 引用服务端。记录两仓提交及工作区改动、构建配置、硬件、版本和是否启用联合摄取。

```text
dotnet build tools/IoTSharp.Benchmarks/IoTSharp.Benchmarks.csproj -c Release -m:1 -p:StaticWebAssetsEnabled=false -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -p:GeneratePackageOnBuild=false
dotnet test IoTSharp.SonnetDB.ContractTests/IoTSharp.SonnetDB.ContractTests.csproj -c Release -m:1 -p:RunIngestionContracts=true --filter "FullyQualifiedName~RemoteShapeSmoke|FullyQualifiedName~RemoteIngestSmoke|FullyQualifiedName~RemotePartitionIsolationSmoke" --logger "console;verbosity=detailed"
dotnet test IoTSharp.SonnetDB.ContractTests/IoTSharp.SonnetDB.ContractTests.csproj -c Release -m:1 -p:RunIngestionContracts=true --filter "FullyQualifiedName~RemoteAttributeProfiles|FullyQualifiedName~RemoteTelemetryProfiles" --logger "console;verbosity=detailed"
```

先完成第一组微测，再运行第二组正式样本。默认使用同配置的 `tools/IoTSharp.Benchmarks/bin/<配置>/net10.0` 客户端。隔离构建时，可将当前测试进程的 `IOTSHARP_INGEST_CLIENT_EXE` 指向本轮构建的 `IoTSharp.Benchmarks.exe` 或非 Windows 的 `IoTSharp.Benchmarks` 绝对路径。宿主仅向子进程环境提供本轮凭据，限制为回环端口。每个测试宿主限时 145 秒，客户端限时 110 秒。退出时核对客户端进程句柄，停止回环服务，校验并清理本例的临时目录。

## 属性

### 客户端属性差量对照

先运行 `FullyQualifiedName~RemoteAttributeCacheSmoke|FullyQualifiedName~RemoteAttributeNativeCacheSmoke`，再运行 `FullyQualifiedName~RemoteAttributeCacheProfiles|FullyQualifiedName~RemoteAttributeNativeCacheProfiles`。这四组入口均需前文的隔离环境及联调开关。单分区每批 8 台、每台 43 个键，双分区每侧各 8 台。每组都用独立客户端进程验证退出和重启。显式校验同值热缓存不读属性表、不写入、不提交，旧消息不覆盖新值，变化键数与事务调用和最终结果匹配。

2026-12-23 本机 Windows Release 回环对照，IoTSharp 基线 00688a8f 加差量缓存，SonnetDB 对应 eb46df6e。下表为单分区、进程首次运行的采样。逐批发布并等待 ACK，包含空闲轮询，不代表持续积压时的吞吐上限。

| 输入 | 校验键数 | 写入键数 | 缓存加 EF 确认消息/秒 | 缓存加多值 SQL 确认消息/秒 |
| --- | ---: | ---: | ---: | ---: |
| 全部相同 | 1,720 | 0 | 65.2 | 63.0 |
| 每设备变化一键 | 1,376 | 32 | 51.0 | 55.7 |
| 全部变化 | 1,376 | 1,376 | 14.8 | 42.4 |

原生组还检查命令实际使用多值主键冲突更新，按 48 行拆分；每设备一键变化的 4 轮共执行 4 条原生语句。两条路径的同值组均为零属性事务。重启后的首轮旧值允许重新预读，不能把磁盘水位当成属性值。设备归属和业务规则仍由平台核验。详细配置见[属性差量](../../docs/design/sonnetmq-attributes.md)。

### 逐键时间更新对照

| 模式 | 设备/批 | 属性/设备 | EF 批量上限 | 同值逐键水位合并 |
| --- | ---: | ---: | ---: | --- |
| `attribute-profile-smoke` | 2 | 2 | 256 | 开 |
| `attribute-profile-64` | 8 | 43 | 64 | 关 |
| `attribute-profile-128` | 8 | 43 | 128 | 关 |
| `attribute-profile-256` | 8 | 43 | 256 | 关 |
| `attribute-profile-256-watermark` | 8 | 43 | 256 | 开 |
| `attribute-profile-256-16` | 16 | 43 | 256 | 关 |
| `attribute-profile-256-16-watermark` | 16 | 43 | 256 | 开 |

每次先插入全量属性，再循环执行同值、每设备一键变化、全量变化。微测一轮，正式样本四轮。每批校验生产和消费位点、事务提交、字段变化与水位计数，并逐设备逐键比对实际值及上报时间。任一核验不符即失败。输出按负载分类，排除初始插入。

- `publishToAckMs` 覆盖发布、空闲轮询等待、保存到实际完成确认。每轮独立发布并核验，含代理转发耗时，不代表连续积压的最高消费速度。
- `sqlBatches`、`sqlSingle` 和 `commits` 按事务内真实请求统计。显式事务中执行的预读也会计入单条 SQL 次数。
- `watermarks` 属于 `unchanged` 子集。相同值仍需保存较新的逐键时间，不能将该计数直接当成免写行数。

## 遥测

| 模式 | 登记和写入 | 无规则决定和确认 |
| --- | --- | --- |
| `telemetry-1`、`telemetry-28` | 分开 | 分开 |
| 同名加 `-combined` | 分开 | 合并 |
| 同名加 `-combined-ingest` | 联合摄取 | 合并 |

微测每批 4 条，2 台设备，预热 2 批，采 1 批。正式样本每批 640 条，124 台设备，预热 2 批，采 24 批。每条包含 1 或 28 个有效业务字段。全部消息在消费前预置，计时从预热末批确认到实测末批确认。逐项验证设备内顺序、时间、摄取键和各业务字段，检查原组位点、归档证明、空活动窗口和各阶段实际调用次数。仅通过响应码无法完成验收。

联合模式显式启用服务端能力与客户端开关，要求真实命中 `ingest`。额外的 `telemetry-1-ingest-fallback-smoke` 只开客户端，要求沿用独立登记和结果记录。常规 `-combined` 仅启用 `decide_ack`。

- `verified` 包含预热，`confirmed`、`points`、`fieldCount` 和速率只对应实测区间。业务字段数排除系统摄取键。
- `p50AckCycleMs`、`p95AckCycleMs`、`p99AckCycleMs` 来自相邻批次确认间隔。正式样本仅 24 个周期，P99 等于该样本最大值。
- 该组使用空规则预查和单消费分区，不验收外部动作、长期稳定性、现场吞吐或生产迁移。故障注入和重启恢复另见 [联调测试](../../IoTSharp.SonnetDB.ContractTests/SonnetDbIngestionContractTests.cs) 和 [原生收件箱合同](../../IoTSharp.SonnetDB.ContractTests/SonnetDbConsumerInboxContractTests.cs)。

## 双分区故障隔离

`RemotePartitionIsolationSmoke` 先在空库准备已排空的单主题旧组与两个新分区，建立实际受保护的收件箱。两个分区先各确认一条，随后向其一发送带保留字段的冲突消息。检查健康状态记录该分区暂停后，再向两个分区各发送一条。故障分区必须保留冲突消息及后缀，正常分区必须确认第二条。最后独立核对监控、归档证明、物理点数、顺序和包含分区主题的原始摄取键。
