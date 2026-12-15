# 第三方应用和车道数据读取 v1

## 管理入口

管理员在 HTTPS 站点左下角的个人中心和信箱上方进入设置，或打开 `/#/settings/integrations`。同时具备两个角色时优先使用租户设置。租户管理员管理本租户直属应用，客户管理员只管理当前租户内本客户的应用。普通用户、公开演示账号和已失效的授权不能操作。管理端每次从 Identity 核对账号、当前角色及归属，禁止从请求指定租户、客户或扩展权限。

| 使用平台登录令牌调用 | 行为 |
| --- | --- |
| `GET /api/IntegrationApplications` | 当前归属的应用列表及最近 50 条审计 |
| `POST /api/IntegrationApplications` | 提交 `{"name":"LaneBoss"}`，名称去除首尾空白后限 1 至 100 字符 |
| `POST /api/IntegrationApplications/{clientId}/rotate` | 轮换密钥并撤销原有应用令牌 |
| `POST /api/IntegrationApplications/{clientId}/disable` | 永久禁用并撤销原有应用令牌 |

管理接口使用平台 ApiResult。创建和轮换时只在本次响应的 data 中返回 clientId、clientSecret，页面关闭后不能重新查看。密钥由 32 字节密码学随机数生成，只保存 SHA-256 摘要。密钥丢失请轮换。成功创建、轮换、禁用、签发和读取记录在 AuditLog，审计不保存令牌、密钥、摘要或设备值。

## 与 LaneBoss 的 HTTPS 协议

服务端要求实际 HTTPS 请求，不接受客户端提供的转发头作为安全证明。内网自签环境需给调用方配置正确的受信证书链，证书 SAN 应匹配实际访问 IP 或主机名。请始终验证服务端证书。保留 HTTP 监听供现有业务使用时，授权、管理和第三方读取仍须走 HTTPS。禁止把真实授权头、密钥、响应体或解密结果写入日志。

1. `POST /oauth2/token` 使用 `Content-Type: application/x-www-form-urlencoded`，授权头为 HTTP Basic，内容是 GUID 格式 clientId、英文冒号和原样密钥的 UTF-8 字节经 Base64 编码。正文用 `grant_type=client_credentials&scope=device.latest.read`。接受的唯一范围为 `device.latest.read`，省略时使用此范围。每个来源 IP 每分钟最多 60 次签发请求，超限为 429。
2. 原始 JSON 响应包含 `access_token`、`token_type`（Bearer）、`expires_in`（300 秒）和 `scope`。不签发刷新令牌。缓存至临近过期时重新申请，401 时只尝试重新签发一次。多实例部署应持久化共享 ASP.NET Core Data Protection 密钥环并设置相同应用标识。应用令牌与用户登录令牌不能互换。
3. 发送 `Authorization: Bearer <access_token>`。首次不传游标，后续请求原样保留键列表并附加经 URL 编码的 `cursor`。游标有效期 15 分钟，绑定应用、凭据版本、租户、客户和测点列表。无效或过期游标返回 400，应重新从第一页读取。按设备 ID 排序，每页 1 至 200 台，默认 200。数据为逐页实时读取，跨页期间设备增删可能改变结果。

```http
GET /api/v1/integrations/devices/latest?pageSize=200&attributeKeys=Id,plazaId,laneNo,stationId,laneId&telemetryKeys=version,Id
```

以下示例是一台缺少部分属性和遥测 Id 的设备。未上报字段直接省略，无值时保留空对象。键名区分大小写，省略整个列表参数时选择该类全部允许键，传空串可跳过其中一类。禁止请求额外字段。时间为各测点自己的 UTC 上报时间。最新已存储值可能滞后，调用方需自行判断新鲜度。

```json
{
  "items": [
    {
      "deviceId": "7f1a0000-0000-4000-8000-000000000001",
      "attributes": { "Id": "001", "plazaId": "P1", "laneNo": "01" },
      "telemetry": { "version": { "value": "V1", "timestamp": "2026-12-15T12:00:00Z" } }
    }
  ],
  "nextCursor": null
}
```

## 仅在服务器本机初始化 LaneBoss

先确认主库已应用 `20261215090000_AddIntegrationApplications`，应用进程已正常加载配置。本命令受服务器本地执行权限和配置文件读取权限保护，没有远程初始化入口。在服务所在环境、相同配置和挂载下使用受控运维身份运行。接收端生成和保管私钥，将核实过指纹的 RSA 公钥交给服务端，公钥必须是单个 SPKI 或 PKCS#1 PEM 块且至少 2048 位。指定两个本机绝对路径，输出文件必须尚不存在。

```text
dotnet IoTSharp.dll --bootstrap-laneboss /run/secure/recipient-public.pem /run/secure/laneboss.bin
```

命令只构建依赖容器，不启动监听或消息消费。它检查未删除的 LaneApp 产品所绑定的有效普通设备，排除网关，要求这些设备和产品一致归属唯一有效租户。无匹配、多租户、归属不一致、重复创建或文件错误均失败。创建的 LaneBoss 应用具有该租户的只读测点范围，涵盖该租户所有未删除设备。初始化操作记为 `local:laneboss-bootstrap`。若只需要某客户的数据，改由该客户管理员在客户设置创建应用。

输出为原始 RSA-OAEP-SHA256 二进制密文，接收端用对应私钥解密得到 UTF-8 JSON，字段为 `clientId` 和 `clientSecret`。解密内容直接交给受保护的凭据存储。命令先独占创建并同步密文文件，再提交数据库。退出码 0 表示保存成功。非零时可能有仅写出但未生效的密文，先核对审计、应用状态和输出文件，不能凭文件存在认定创建成功。重复运行不会覆盖输出文件或轮换已有应用。

## 旧版 SonnetDB 与回退

保留 5.2.0 依赖。新增的是 IoTSharp 关系库表和归属索引，不升级 SonnetDB 引擎，不要求新版本的 latest 或写回执接口。旧版环境保持 `SonnetDB:PointReceiptEnabled=false`。SQLite、PostgreSQL、MySQL、SQL Server、Oracle 和 SonnetDB 都提供增量迁移，回滚旧应用时可保留新表。数据库 Down 操作会删除应用记录。

SonnetDB 时序库按设备独立测量，批量发出 DESCRIBE 和按字段取最新值的只读 SQL。使用既有 `/sql/batch`，单次最多 128 条语句。未命中缓存且两列均存在时，200 台需要两次批量描述和四次批量读数。只有明确缺表才会检查一次测量目录并重试交集。异常、截断和超时返回 503，避免把故障记成缺测。关系型最新值走批量查询。独立 Taos、IoTDB、InfluxDB 后端目前仅支持属性请求，指定 `telemetryKeys=` 跳过遥测。

历史版本 c42e7044 有批量 SQL 协议。现场 931ec486 未在本地源码中解析，需由发布侧验证该具体镜像的批量 SQL、权限、缺表处理及分页。单条 SQL 在默认 Auto 下可能使用帧协议，若现场代理只支持 REST，可在遥测连接串中明确 `Protocol=Rest`。验证时核对一台真实设备的两个独立时间戳、第二页和末页空游标，抽验撤销后旧令牌被拒绝。读取失败时保留原有数据，不触发队列重放或版本升级。
