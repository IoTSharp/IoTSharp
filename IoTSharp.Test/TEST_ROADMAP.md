# IoTSharp 测试路线图

本文档记录 `IoTSharp.Test` 的集成测试路线。集成测试使用一个通用 `AppFixture`，通过 `IOTSHARP_TEST_PROFILE` 选择关系库、时序库、KV、事件存储和消息队列组合。

## 总体思路

测试代码采用“一套业务测试套件，多套测试配置”的方式组织：

- `IoTSharpBusinessTestSuite<TFixture>` 只描述 IoTSharp 业务行为，不关心具体基础设施。
- `AppFixtureProfileCatalog` 负责启动所选 profile 的容器、生成连接串和注入 `IoTSharpTestProfile`。
- 配置契约由 `TestProfileContractTests` 固化，先保证枚举、连接串键名、CAP Store/MQ 选择与 `Startup` 读取方式一致。
- CAP 和 SonnetMQ profile 使用同一个通用 AppFixture 和业务套件运行。直接依赖 SndbMqClient、故障注入拦截器、嵌入式 SonnetDB 连接或租约资格的底层组件测试保留专项结构。

## 第一阶段目标

基础设施全部使用 Testcontainers 启动，当前 profile 包括：

- `postgresql-timescale-redis-rabbitmq-cap`
- `sqlite-influxdb-redis-rabbitmq-cap`
- `mysql-influxdb-inmemory-cap`
- `postgresql-timescale-redis-kafka-cap`
- `sonnetdb-container`

profile 连接串和中间件选择集中在 `AppFixtureProfileCatalog`，测试类不直接依赖 provider 类型。

## 覆盖范围

第一阶段优先覆盖 IoTSharp 开源主平台的核心业务闭环：

- 安装与登录：初始化实例、创建根用户、登录、JWT 鉴权。
- 设备管理：设备创建、详情读取、更新、删除，校验访问令牌生成。
- 遥测写入与查询：HTTP 上报遥测，查询最新值和历史值，确认数据进入 InfluxDB。
- Edge Runtime：注册、心跳、能力上报、节点列表、采集配置拉取。
- API 合约：OpenAPI 暴露路由与 ASP.NET Core endpoint route 保持一致。

第二批补齐：

- 属性、事件、告警的上报与查询。
- 产品、设备模板、设备分组、客户与租户关系。
- 规则引擎触发、CAP 事件发布与消费结果验证。
- Edge Runtime 使用 access token 拉取采集配置的路由冲突修复：当前 32 位 hex token 可被 ASP.NET Core 识别为 `{id:guid}`，第一阶段测试先通过管理端 GUID 路由验证配置读写。
- Blob、证书、MQTT/CoAP/HTTP 多协议入口的关键路径。
- 健康检查、重试、并发写入、容器异常恢复。

## 测试方法

- 业务测试只通过公开 API 调用，不直接写数据库。
- 每个 fixture 独立启动依赖容器，测试数据使用随机名称或随机设备 ID，避免测试间污染。
- 对 CAP 和时序写入保留短轮询等待，避免异步处理造成偶发失败。
- 失败时优先定位为配置错误、容器启动错误、迁移/初始化错误、业务断言错误四类。
- 不在测试代码中写真实密钥；容器 token、JWT key、账号密码只使用测试占位值。

## 当前文件分工

- `IoTSharpTestProfile.cs`：描述测试 profile 并生成 Host 配置键值。
- `AppFixture.cs`：持有应用宿主、容器和临时目录生命周期。
- `AppFixtureProfileCatalog.cs`：集中定义 provider profile 和容器 builder。
- `IoTSharpBusinessTestSuite.cs`：跨 profile 复用的业务测试。
- `Integration/ProviderMatrix/ProviderMatrixBusinessTests.cs`：把通用 fixture 绑定到业务测试套件。
- `Contracts/Profiles/TestProfileContractTests.cs`：验证当前 profile 配置契约和枚举能力边界。

## 目录布局

测试项目根目录集中放置测试宿主、通用 fixture、profile 定义、provider 组合启动参数和程序集级测试集合定义。这样需要调整测试启动方式时，可以在根目录定位共享入口。

功能测试按业务边界和测试范围分级存放：

- `Api` 按账户、告警、授权、合约、运维和冒烟测试划分。
- `Configuration` 按配置属性和配置租约划分。
- `Contracts` 放置跨模块语义合约和测试 profile 合约。
- `Dashboard/Trends` 放置趋势查询和采集器测试。
- `Devices` 按证书和设备健康检查划分。
- `Edge` 按 Edge 合约和任务并发划分。
- `Integration` 放置 provider 矩阵、Release Center 和 SonnetDB 端到端测试。
- `Persistence/SonnetDB` 放置 SonnetDB provider、迁移、升级和存储测试。
- `ReleaseCenter/Receipts` 放置发布任务回执来源和审计测试。
- `Runtime` 按事件总线、脚本解释器和序列化划分。
- `Tenancy/Storage` 放置租户 Blob 路径测试。
- `Transport` 按 CoAP、MQTT 和多协议端到端入口划分。

目录层级表达测试范围，所有测试仍属于 `IoTSharp.Test` 程序集，并按目录映射到对应子命名空间。既有测试集合和 profile 规则继续集中复用，便于按新的 fully qualified name、profile 和集合规则执行。

## 命名空间和注释约定

- 子目录对应 `IoTSharp.Test` 下的同名命名空间，例如 `Transport/Coap` 使用 `IoTSharp.Test.Transport.Coap`。
- 根目录的共享宿主、fixture、profile 和程序集集合定义使用 `IoTSharp.Test`。
- 测试类、fixture 类、辅助类和方法使用中文 XML 注释说明测试目的、资源生命周期或辅助行为。
- profile 选择、权限判断、协议分派、重试、回滚、异常清理等关键分支使用中文行内注释说明分支意图。

## 执行命令

优先执行一个 profile：

```powershell
$env:IOTSHARP_TEST_PROFILE = "sqlite-influxdb-redis-rabbitmq-cap"
dotnet test IoTSharp.Test\IoTSharp.Test.csproj --filter "FullyQualifiedName~ProviderMatrixBusinessTests|FullyQualifiedName~TestProfileContractTests"
```

如果只验证配置契约：

```powershell
dotnet test IoTSharp.Test\IoTSharp.Test.csproj --filter "FullyQualifiedName~TestProfileContractTests"
```

## 验收标准

- 容器能从空环境启动并完成 IoTSharp 安装。
- 所选 profile 能完成身份、租户、客户、设备等主业务写入。
- 所选时序数据库能查询到 HTTP 上报的遥测最新值和历史值。
- CAP 能使用 profile 指定的消息队列和事件存储组合正常初始化。
- 测试代码不依赖本机预装数据库、消息队列或时序库。

## SonnetDB 专项边界

`sonnetdb-container` 通过通用 AppFixture 运行 SonnetDB 主业务、时序、缓存、对象存储、SonnetMQ、Quartz 和 HTTP、MQTT、CoAP 业务测试。直接依赖 SndbMqClient、嵌入式 SonnetDB、故障注入拦截器和租约资格的底层测试仍保留专用测试结构。
