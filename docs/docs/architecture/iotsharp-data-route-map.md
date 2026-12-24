# IoTSharp 数据路线图

这份路线图描述设备和网关数据进入 IoTSharp 后的当前实现路径。它把协议入口、身份校验、消息总线、持久化、规则链、动作回执和查询边界放在同一张图中。

## 先看完整主图

```mermaid
flowchart LR
  subgraph Devices[设备与网关]
    D[Device]
    G[Gateway 与子设备]
  end

  subgraph Ingress[协议接入]
    M[MQTT<br/>devices/{devname}/telemetry<br/>devices/{devname}/attributes]
    H[HTTP<br/>POST /api/Devices/{access_token}/Telemetry<br/>POST /api/Devices/{access_token}/Attributes]
    C[CoAP<br/>POST devices/{device}/telemetry|attributes|alarm<br/>POST gateways/{gateway}/telemetry|attributes]
  end

  subgraph Normalize[身份与载荷归一化]
    Auth[AccessToken / DeviceIdentity<br/>设备、网关和目标匹配]
    P[PlayloadData<br/>DeviceId + MsgBody + DataSide + DataCatalog]
  end

  subgraph Bus[发布与队列]
    IP[IPublisher]
    SMQ[SonnetMQ<br/>UTF-8 JSON<br/>按设备和分区路由]
    CAP[CAP 按配置选择<br/>iotsharp.services.datastream.*]
  end

  subgraph Consume[后台消费]
    Pull[SonnetMqEventBusWorker<br/>pull + bounded worker]
    Sub[EventBusSubscriber]
    Ack[ACK / receipt<br/>完成当前处理路径后推进位点]
  end

  subgraph Persist[平台持久化]
    AL[AttributeLatest<br/>queued attribute delta]
    TS[Telemetry storage<br/>TelemetryData / SonnetDB time series]
    Alarm[Alarm / OccurredAlarm]
  end

  subgraph Rule[当前规则运行时]
    Pre[规则预查与绑定缓存<br/>DeviceRules + mount type]
    FRP[FlowRuleProcessor]
    Graph[FlowRule + Flow<br/>StartEvent + Conditionexpression]
    Nodes[ProcessCoreAsync<br/>legacy node executor / scripts]
    Result[FlowOperation<br/>NodeStatus + Data + Step]
  end

  subgraph Output[规则输出与查询]
    Action[短动作<br/>telemetry / attribute / event / alarm / notification / RPC]
    Query[HTTP / GraphQL / MCP<br/>latest、history、event 和 operation 查询]
    Evidence[BaseEvent + FlowOperation<br/>旧规则证据]
  end

  subgraph M6[M6-A 新合同，当前为合同层]
    RM[RuleMessage v1<br/>single primary originator]
    Manifest[RuleNodeManifest<br/>registry + schema]
    Trace[RuleExecution + RuleStepTrace<br/>relation + timing + error]
  end

  D --> M
  G --> M
  D --> H
  G --> H
  D --> C
  G --> C

  M --> Auth
  H --> Auth
  C --> Auth
  Auth --> P --> IP
  IP --> SMQ
  IP --> CAP
  SMQ --> Pull --> Sub
  CAP --> Sub

  Sub --> AL
  Sub --> TS
  Sub --> Alarm
  Sub --> Pre
  Pre --> FRP --> Graph --> Nodes --> Result
  Nodes --> Action
  Result --> Evidence
  AL --> Query
  TS --> Query
  Alarm --> Query
  Evidence --> Query
  Sub --> Ack
  Ack -. "confirmed offset" .-> SMQ

  P -. "待接入真实执行路径" .-> RM
  Nodes -. "待接入 manifest registry" .-> Manifest
  Result -. "待接入稳定 trace 查询" .-> Trace

  classDef protocol fill:#e8f1ff,stroke:#4f78b8,color:#16345c
  classDef queue fill:#eef8ef,stroke:#5c9a67,color:#1f4c28
  classDef storage fill:#fff4dc,stroke:#bb8736,color:#5d3d0c
  classDef rule fill:#f5eafe,stroke:#9966bb,color:#4c2768
  classDef pending fill:#f3f3f3,stroke:#8b8b8b,color:#4a4a4a,stroke-dasharray: 6 4

  class M,H,C protocol
  class IP,SMQ,CAP,Pull,Sub,Ack queue
  class AL,TS,Alarm,Query,Evidence storage
  class Pre,FRP,Graph,Nodes,Result,Action rule
  class RM,Manifest,Trace pending
```

## 一条遥测消息的实际顺序

1. 设备或网关选择 MQTT、HTTP 或 CoAP 入口。
2. 协议入口解析载荷，并通过 access token、DeviceIdentity 或 MQTT 会话身份确定设备。
3. MQTT 和 HTTP 将数据转换成 `PlayloadData`。CoAP 先校验路由目标和 JSON 载荷，再走同一套 `IPublisher`。
4. `IPublisher` 将消息发送到 SonnetMQ 或 CAP。SonnetMQ 在启用分区时按设备稳定路由，确保同一设备的消息保持顺序。
5. `EventBusSubscriber` 先完成持久化。遥测先写 Telemetry 存储，属性先写 `AttributeLatest` 或 queued attribute delta，告警先写告警记录。
6. 持久化成功后才进入规则预查和规则执行。批量遥测只对已确认的连续前缀推进规则阶段。
7. 规则预查读取设备绑定和挂载事件。规则执行仍使用历史 `FlowRule`、`Flow`、`FlowOperation` 和 `BaseEvent`。`FlowOperation` 是否持久化还受旧的 trace 开关和测试路径影响，不能把每次运行都理解为完整操作记录已经落库。
8. 规则图从 `bpmn:StartEvent` 开始，`ProcessCondition` 根据 `Conditionexpression` 选择后续连线，`ProcessCoreAsync` 执行节点、脚本或 `TaskExecutor`。
9. 节点可以产生遥测、属性、事件、告警、通知或短 RPC。软件包、OTA、配置发布和长周期审批由 Release Center 负责。
10. 旧规则证据进入 `BaseEvent` 和 `FlowOperation`。最新数据、历史数据、告警和旧规则操作由现有 HTTP、GraphQL 或 MCP 查询路径读取。

## 三种入口的区别

| 入口 | 当前入口 | 成功响应代表的范围 | 后续处理 |
| --- | --- | --- | --- |
| MQTT | `devices/{devname}/telemetry`、`devices/{devname}/attributes` | MQTT 发布方已经确认消息入队 | 后台消费者继续持久化和规则执行 |
| HTTP | `POST /api/Devices/{access_token}/Telemetry`、`Attributes` | `IPublisher.Publish*` 已完成调用。入队未确认返回 HTTP 503 | 活动通知单独处理，持久化和规则继续异步执行 |
| CoAP | `devices/{device}/...`、`gateways/{gateway}/...` | CoAP 业务分发已完成 `IPublisher.Publish*` | 后台消费者继续持久化和规则执行 |

协议成功、消息入队确认、数据持久化完成、规则业务完成属于四个不同层次。协议响应不能单独证明规则已经完成。

## 规则链内部图

```mermaid
flowchart TD
  Stored[已完成存储的 PlayloadData]
  Check[规则预查<br/>cache + DeviceRules + mount type]
  Dispatch[TelemetryRuleDispatcher<br/>同设备顺序<br/>最多 16 个设备 worker]
  Run[FlowRuleProcessor.RunRules<br/>或 RunReceiptRulesAsync]
  Load[加载 FlowRule 与 Flow]
  Start[bpmn:StartEvent]
  Condition[ProcessCondition<br/>空条件直通<br/>条件表达式判定]
  Node[ProcessCoreAsync<br/>bpmn:Task / script / executor]
  Fail[NodeStatus = 2 / 3<br/>失败或超过最大深度]
  End[bpmn:EndEvent]
  Op[FlowOperation 列表]
  Event[BaseEvent<br/>旧业务证据]
  Action[TaskActions<br/>发布告警、遥测、属性、通知或短 RPC]

  Stored --> Check --> Dispatch --> Run --> Load --> Start --> Condition --> Node
  Node -->|继续| Condition
  Node -->|失败| Fail
  Node -->|结束| End --> Op --> Event
  Node --> Action
  Action -->|通过 IPublisher 再入总线| Stored
```

SonnetMQ 普通路径按设备分组执行，同一设备的消息保持原顺序。不同设备可以并发，当前上限为 16 个 worker。逐点回执路径还会记录规则执行凭证，数据库规则读取失败时保留原消息，不把未知结果当成成功。

## 回执和失败边界

```mermaid
sequenceDiagram
  participant Dev as Device / Gateway
  participant In as MQTT / HTTP / CoAP
  participant Pub as IPublisher
  participant Q as SonnetMQ / CAP
  participant Store as EventBusSubscriber
  participant Rule as FlowRuleProcessor

  Dev->>In: telemetry / attributes / alarm
  In->>Pub: PlayloadData 或 CreateAlarmDto
  Pub-->>In: publish accepted
  In-->>Dev: protocol success
  Pub->>Q: queue message
  Q->>Store: consume message
  Store->>Store: persist data
  Store->>Rule: run only after storage success
  Rule-->>Store: FlowOperation / rule result
  Store-->>Q: ACK or receipt after current path completes
  Q-->>Pub: offset advances
```

活动状态通知和数据入队回执分开处理。HTTP 和 MQTT 的入口在数据入队成功后就可以返回成功，CoAP 的 Success 也表示业务分发完成。规则节点的 `NodeStatus`、规则业务结果和协议层的 HTTP/MQTT/CoAP 确认不能混用。

## M6-A 当前接入状态

`IoTSharp.Contracts` 已经提供以下版本化合同和 Schema。

- `RuleMessage v1`
- `RuleRelation v1`
- `RuleNodeManifest v1`
- `RuleExecution v1`
- `RuleStepTrace v1`
- 历史 `BaseEvent` 输入的兼容读取

这些合同目前还没有替换 `FlowRuleProcessor` 的真实执行路径，也没有新增稳定的 trace 查询 API。图中的 M6-A 虚线部分表示下一步接入面。现场 O4 灰度与回滚、O5 真实规则流量和 trace 回看仍需单独取证。

## 代码索引

| 责任 | 代码位置 |
| --- | --- |
| MQTT server、鉴权和 topic routing | `IoTSharp/Extensions/MqttExtension.cs`、`IoTSharp/Services/MQTTService.cs` |
| MQTT telemetry 和 attributes | `IoTSharp/Services/MQTTControllers/TelemetryController.cs`、`AttributesController.cs` |
| MQTT gateway 子设备批量上报 | `IoTSharp/Services/MQTTControllers/GatewayController.cs` |
| HTTP telemetry 和 attributes | `IoTSharp/Controllers/DevicesController.cs` |
| CoAP device、gateway 和 payload 分发 | `IoTSharp/Services/Coap/CoapPlatformResources.cs`、`CoapBusinessDispatcher.cs` |
| 统一发布接口 | `IoTSharp.EventBus/IPublisher.cs`、`EventBusPublisher.cs` |
| SonnetMQ 发布与主题路由 | `IoTSharp.EventBus.SonnetMQ/SonnetMqPublisher.cs`、`SonnetMqEventBusTopics.cs` |
| CAP 发布路径 | `IoTSharp.EventBus.CAP/CapPublisher.cs` |
| 消费、存储和规则门禁 | `IoTSharp.EventBus/EventBusSubscriber.cs` |
| 遥测设备顺序和并发 | `IoTSharp.EventBus/TelemetryRuleDispatcher.cs` |
| 历史 FlowRule 图执行 | `IoTSharp/FlowRuleEngine/FlowRuleProcessor.cs`、`SimpleFLowExcutor.cs` |
| M6-A 合同层 | `IoTSharp.Contracts/RuleChainContractDtos.cs` |

## 需要持续关注的旧路径

- `PushDataToRuleChains` 是历史 RAW 兼容入口，当前仍直接调用旧规则执行器。
- `RulesController.GetFlowOperations` 读取旧事件时需要保持租户和客户范围过滤，后续稳定 trace 查询不能复用未约束的旧读取路径。
- 当前生产执行仍然以 `FlowRule`、`Flow`、`FlowOperation` 和 `BaseEvent` 为主，M6-A 合同层还没有替换它们。
