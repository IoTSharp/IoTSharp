# IoTSharp.Contracts

IoTSharp.Contracts is the versioned contract package for IoTSharp platform and edge integration.

M2 #027 publishes these edge contracts as the current cloud-edge boundary:

- `edge-node-v1`: EdgeNode registration, heartbeat, capability, runtime status, and platform snapshot DTOs.
- `collection-config-v1`: collection runtime configuration and assignment snapshot DTOs.
- `edge-task-v1`: EdgeTask request, state, receipt, and state machine DTOs.
- `release-package-v1`: minimal ReleasePackage metadata for software update publication.

M2 #029 keeps `semantic-core-v1` as the semantic and protocol-binding basis for M3 Collection Template work. It covers protocol-neutral assets, semantic points, Modbus TCP/RTU, OPC UA, MQTT, and custom protocol bindings.

The `health-observation-v1` contract references a semantic point and records the observed Device, collection source, sample quality, sample and receipt times, and mapping version. A supplied expiry is measured from sample time. Missing sample time or expiry yields unknown freshness, and omitted quality defaults to `unknown`. See the [sample payload](examples/health-observation.v1.sample.json).

The `device-state-v1` contract keeps connection, activity, data freshness, and functional state separate. Missing source time, expiry policy, or functional evidence remains `Unknown`. See the [schema](device-state.v1.schema.json) and [sample payload](examples/device-state.v1.sample.json).

M6-A adds the versioned RuleChain execution boundary. `rule-message-v1` carries one primary originator, a trace ID, a real-time payload and controlled Product, Asset, Gateway, EdgeNode and Collection Template context. `RuleRelation` keeps Success, Failure, Timeout, Error and Unmatched as stable core outcomes. `RuleNodeManifest`, `RuleExecution` and `RuleStepTrace` describe bounded node capability and the minimum input, output, relation, timing and error evidence needed for replay. The package contains `rule-message-v1.schema.json`, `rule-relation-v1.schema.json`, `rule-node-manifest-v1.schema.json`, `rule-execution-v1.schema.json` and `rule-step-trace-v1.schema.json`. Legacy `BaseEvent` payloads can be read through the compatibility adapter without changing historical storage.

The package also includes JSON Schema files under `schemas/`, markdown design notes under `docs/`, and sample payloads under `examples/`.
