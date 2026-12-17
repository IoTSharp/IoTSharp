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
