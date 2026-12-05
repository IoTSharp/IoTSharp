# IoTSharp provider integration matrix

## Scope

The provider suite starts the real database, time-series database, cache and message broker with Testcontainers. One generic `AppFixture` owns the application host and container lifetime. A profile describes the provider combination and is passed to the fixture during setup.

The business suite receives a profile-driven application context. Test methods use the application API and do not inspect the selected provider type. Adding a provider combination means adding a profile factory and registering it in the profile catalog.

The first business suite covers installation, administrator login, device lifecycle, Product and Asset binding, telemetry ingestion, latest-value queries, history, aggregation, attributes, rules and edge task contracts. The transport suite adds HTTP, MQTT and CoAP input and verifies the result through Swagger API queries.

## Initial combinations

| Profile key | Relational database | Time-series database | KV cache | Event bus framework | Event store | Message queue | Status |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `postgresql-timescale-redis-rabbitmq-cap` | PostgreSQL with TimescaleDB image | TimescaleDB | Redis | CAP | PostgreSQL | RabbitMQ | Initial matrix |
| `sqlite-influxdb-redis-rabbitmq-cap` | SQLite | InfluxDB | Redis | CAP | InMemory | RabbitMQ | Initial matrix |
| `mysql-influxdb-inmemory-cap` | MySQL | InfluxDB | InMemory | CAP | MySQL | InMemory | Initial matrix |
| `postgresql-timescale-redis-kafka-cap` | PostgreSQL with TimescaleDB image | TimescaleDB | Redis | CAP | PostgreSQL | Kafka | Initial matrix |
| `sonnetdb-container` | SonnetDB | SonnetDB | SonnetDB | SonnetMQ | InMemory | SonnetMQ | Profile-driven matrix |

The profile catalog is the only place where provider-specific connection strings and container builders are defined. The CAP profiles vary the event store and message queue independently where the provider supports the selected combination. The SonnetDB profile uses the native SonnetMQ path and keeps its queue recovery tests separate from CAP.

The same CI job runs each profile by setting `IOTSHARP_TEST_PROFILE`. The test class and fixture type stay unchanged across matrix entries.

## Event bus framework decision

CAP remains the general provider matrix because the repository already contains its event store and transport registrations for PostgreSQL, MySQL, RabbitMQ and Kafka.

SonnetMQ remains the second event bus framework because the repository already contains its publisher, subscriber, worker, offset confirmation, retry and recovery implementation. Its business profile uses SonnetDB for the platform, telemetry, cache and event queue stores.

Shashlik was removed from the active solution because application startup rejected it and its provider implementation was incomplete for the required combinations.

NServiceBus remains an isolated placeholder project. Its publisher methods throw `NotImplementedException`, and it has no endpoint lifecycle, message handlers, transport configuration, persistence or health checks in this repository. It is excluded from the matrix until a separate implementation is approved.

MassTransit is a possible future third-party option. Introducing it requires a separate adapter, message contracts, endpoint lifecycle, transport configuration and persistence design. It is outside the initial matrix.

## Assertions

Each business test runs against every selected profile and checks the actual API response and persisted effect. An asynchronous request is complete only after a bounded API poll observes the expected value. The test body receives only the generic application context and profile data needed to create input values.

- HTTP telemetry is submitted through `/api/Devices/{token}/Telemetry`.
- MQTT telemetry and attributes are submitted through the device MQTT topics.
- CoAP telemetry and attributes are submitted through the device CoAP resources.
- Latest values are read through the device telemetry and attribute Swagger endpoints.
- History is read through the telemetry data endpoints.
- Aggregates are requested through the telemetry query endpoint with explicit time windows and intervals.
- Duplicate submissions are included in the expected sample set. The test computes the expected aggregate from the actual submitted values.
- Numeric, boolean, string, JSON and DateTime payloads are included in the HTTP transport test.
- Every wait has a cancellation token, a maximum attempt count and a test-level timeout.

## Excluded external dependencies

Email delivery, external AI services, external Blob services, release package external storage and other third-party service credentials are outside this integration matrix and CI workflow. They require a separate environment contract and are not replaced with mocks or local containers.

## Local execution

Restore and build the test project with PowerShell 7.

```powershell
dotnet restore IoTSharp.Test\IoTSharp.Test.csproj
dotnet build IoTSharp.Test\IoTSharp.Test.csproj --no-restore
```

Run the same test class against one profile after Docker is available. The profile is selected by `IOTSHARP_TEST_PROFILE`.

```powershell
$env:IOTSHARP_TEST_PROFILE = "postgresql-timescale-redis-rabbitmq-cap"
dotnet test IoTSharp.Test\IoTSharp.Test.csproj --no-restore --filter "FullyQualifiedName~ProviderMatrixBusinessTests|FullyQualifiedName~TransportApiIntegrationTests|FullyQualifiedName~ApiContractTests|FullyQualifiedName~ApiSmokeTests|FullyQualifiedName~ApiAuthorizationCoverageTests|FullyQualifiedName~AccountApiIntegrationTests|FullyQualifiedName~AlarmApiIntegrationTests"
```

Testcontainers owns the containers created by the generic fixture. Each profile limits startup to five minutes and the fixture disposes its own containers and temporary directories.

## GitHub Actions execution

The `provider-matrix.yml` workflow runs the same Testcontainers tests on `ubuntu-latest`. It can be started manually and runs on the scheduled matrix job. The workflow uploads the test result directory and container diagnostics when a run fails.
