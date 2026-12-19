# IoTSharp.Benchmarks

本项目包含 CoAP 压测和 SonnetDB 摄取联调。

## SonnetDB 摄取联调

`--sonnetdb-ingestion` 由独立合同测试启动。测试使用一次性回环服务端、随机库和分离的写入及只读凭据，验证 43 键属性保存、迟到补报、消息确认和遥测核验。请按[联调记录](../../docs/design/telemetry-catchup-20261218.md)先构建客户端并运行两键样本。测试会在实例中创建数据库，只能使用一次性测试实例。

## BenchmarkDotNet

```powershell
dotnet run -c Release --project tools/IoTSharp.Benchmarks -- --filter *Coap*
```

覆盖项：

- IoTSharp 推荐 CoAP path 约定匹配。
- CoAP.NET endpoint matcher 与 resource tree 构建。
- CoAP telemetry UTF-8 payload 解析。
- CoAP alarm payload 的 System.Text.Json source generation 解析与 DTO 映射。

## CoAP 压测 Runner

先启动 IoTSharp 并启用 `CoapServer`，再运行：

```powershell
dotnet run -c Release --project tools/IoTSharp.Benchmarks -- --coap-load --uri coap://127.0.0.1:5683/devices/device-001/telemetry --token "<device-access-token>" --requests 10000 --concurrency 32
```

说明：

- 压测 runner 通过真实 UDP CoAP POST 写入平台推荐 route。
- `--block-size` 可调小以覆盖 Blockwise 分片压力。
- payload 字典会交给事件总线，不做对象池复用；只池化或复用不会逃逸的临时结构，避免压测优化破坏业务所有权。

## SonnetMQ 遥测追赶回环验证

在仓库根目录使用同一配置构建客户端和联调项目。联调项目引用本机 `D:\source\SonnetDB`，自动建立临时目录、随机凭据与回环端口，结束后回收实例。先用 2 台设备、4 条一批的用例验证链路，再运行完整对照。

```powershell
dotnet build tools/IoTSharp.Benchmarks/IoTSharp.Benchmarks.csproj -c Release
dotnet test IoTSharp.SonnetDB.ContractTests/IoTSharp.SonnetDB.ContractTests.csproj -c Release -p:RunIngestionContracts=true --filter "FullyQualifiedName~RemoteTelemetryCatchup&DisplayName~smoke"
dotnet test IoTSharp.SonnetDB.ContractTests/IoTSharp.SonnetDB.ContractTests.csproj -c Release -p:RunIngestionContracts=true --no-build --filter "FullyQualifiedName~RemoteTelemetryReceipt" --logger "console;verbosity=detailed"
dotnet test IoTSharp.SonnetDB.ContractTests/IoTSharp.SonnetDB.ContractTests.csproj -c Release -p:RunIngestionContracts=true --no-build --filter "FullyQualifiedName~RemoteTelemetryCatchup" --logger "console;verbosity=detailed"
```

两个固定列对照组分别使用 124 台交错设备、每批 640 条，先预热 2 批，再计时 24 批。起止时间取自预热末批与测试末批的正常确认，包含实际拉取、解码、遥测存储、空绑定缓存与数据库预查、ACK。每个用例另行逐条回读 16,640 个摄取键、时间及业务值。重投、非完整批次、额外记录、位点或内容不符均判失败。合成队列和本机短测不能证明生产持续吞吐，非空规则与字段冲突需结合单独的回归及现场观测。

三组稀疏负载均预建 14 个数值字段，设备每次只轮流上报其中一个，保持相同的消息顺序、批次规模、规则预查和最终回读。每个点附原始毫秒与摄取键，逐行检查其余 13 列为空。模式名末尾加 `-smoke` 可运行小样本。

| 模式 | 实际写入路径 | 计时阶段预期写入请求 |
| --- | --- | --- |
| `telemetry-changing` | SQL 存储 | 120 次 SQL |
| `telemetry-line` | 仅测试进程注册的实验适配器，访问 `/api/v2/write` | 24 次 HTTP POST |
| `telemetry-receipt` | 正式 `SonnetDbReceiptWriter` 多设备模式，访问 `/v1/db/{db}/points/receipts/{batchId}` | 24 次 HTTP POST，0 次补查 |

回执模式在回环平台库中创建同一租户的合成设备。存储计时包含通过平台上下文核实租户、回执请求、逐点结果及 SQLite 账本，端到端计时还包含空绑定规则凭证。每批正常确认时校验累计写入 POST 数，租户和规则查询另计。输出的 `journalBytes` 是整轮结束时 SQLite 主文件、WAL 和共享内存文件的长度合计，含预热批次。临时账本由联调宿主随本次测试目录回收。

`RemoteTelemetryReceiptPrefix` 向真实回环主队列发布四条消息，在 HTTP 处理器收到成功回执后，将第三点模拟成未决，直到第三次 GET 才返回完整结果。每次 GET 前分别验证消费位点为 0、2、2，最终为 4。整个用例只允许一次写入请求，正常确认必须分两次各两条，最后回读四个物理点。

`RemoteTelemetryReceiptRecovery` 使用两个独立客户端进程访问同一回环库和账本。第一个进程向正式订阅处理器交付四条同毫秒消息，在收到真实成功响应后丢弃 POST 和首次 GET 的响应，核对没有执行规则。第二个进程只能 GET 原批次，核对第三条类型冲突前的连续成功前缀。再模拟独立处理拒绝项后的重分批，检查前缀规则不会重复，后缀不重写。最后通过 `points-at` 逐字段核对摄取键、浮点数、64 位整数、布尔、字符串和嵌套 JSON 原文。该故障用例直接调用订阅处理器，不涉及生产队列、死信操作或真实外部动作。

实验适配器只接受指定合成序号和数值，不处理生产输入。它省略通用字段映射及逐语句回执检查，因此测得的是整条实验路径的潜力。HTTP 204 无法提供逐点写入确认，断链时也缺少可追溯的逐点结果。禁止根据此成绩将实验适配器直接注册为生产存储。
