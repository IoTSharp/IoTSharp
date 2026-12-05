# IoTSharp API coverage matrix

This inventory records the current evidence boundary for the frontend-facing `/api` surface. A route can have OpenAPI, anonymous authorization and smoke coverage while still needing a business assertion. The matrix uses the strongest current evidence for each area.

| API area | Current evidence | Status | Next profile-driven work |
| --- | --- | --- | --- |
| Installer and login | Installation and login are exercised by `IoTSharpBusinessTestSuite`, with OpenAPI and authorization checks | Covered | Add refresh-token and logout assertions |
| Tenant and customer scope | `TenantCustomerScopeTests` and public-registration tests cover tenant claims, customer scope, deleted objects and cross-tenant denial | Covered | Add HTTP CRUD parity for every frontend tenant filter |
| Account users | `AccountApiIntegrationTests` covers create, list, detail, modify, lock and unlock | Covered | Add refresh-token and password-change API assertions |
| Account delete | Frontend calls `/api/Account/{id}`, while `AccountController` currently has no matching delete action | Missing backend route | Decide whether to add the action or remove the frontend call, then add a semantic test |
| Products and product data | Business suite and existing product tests cover save, update, product-device creation, defaults, data definitions and mappings | Covered | Add negative duplicate-token and cross-tenant cases |
| Devices and identities | Business suite, certificate scope, edge contracts and edge task tests cover lifecycle, access tokens, X509 scope and runtime contracts | Covered | Add explicit invalid-token and deleted-device API assertions for every input channel |
| Assets and relations | Business suite and asset regression tests cover CRUD, relation validation, duplicate point normalization and removal | Covered | Add nested asset hierarchy and cross-tenant relation cases |
| Telemetry latest and history | HTTP, MQTT and CoAP transport tests verify final values through Swagger API queries | Covered | Add binary/XML payloads and explicit empty-window behavior |
| Telemetry aggregation | Transport test runs all aggregate functions and computes candidate values from API history to handle provider time buckets | Covered with provider semantics | Add fixed timestamp ingestion API or contract if exact cross-provider buckets are required |
| Attributes | HTTP/MQTT/CoAP and business suites cover client and server-side attribute updates and reads | Covered | Add duplicate update and deleted-device cases across all profiles |
| Alarms | `AlarmApiIntegrationTests` covers occurred, list, acknowledge and clear. SonnetMQ tests cover MQTT alarm persistence | Covered | Add alarm originator search and cross-tenant denial |
| Rules | Business suite covers save, bind, trigger and flow-event query. SonnetDB suite covers the same path through SonnetMQ | Covered | Add invalid executor, duplicate bind and rule deletion cases |
| Edge runtime | Business suite covers registration, heartbeat, capability report and collection config. Edge task tests cover dispatch and receipts | Covered | Add all receipt terminal states and retry endpoint through the profile matrix |
| Collection templates | Release and configuration tests cover publish, immutable versions and assignment state | Covered in configuration tests | Add list/detail/validate/preview/runtime-config endpoint assertions |
| Release Center | `AppWithSqliteTest` covers software, script, firmware, asset scope, device scope, configuration rollout and rollback | Covered in profile suite | Add explicit plan metadata/list/detail/pause/resume/receipt negative cases |
| Dashboard, health and metrics | Operational endpoint tests and dashboard tests cover selected responses and trend persistence | Partial | Add response-schema assertions for every frontend dashboard API |
| Personal center and inbox | Personal center tests cover profile and inbox behavior | Covered | Add avatar and unread-count API assertions where storage is local |
| Dictionary and dynamic forms | Swagger smoke and contract checks exist, but there is no complete CRUD semantic suite | Partial | Add profile-driven dictionary group, dictionary and dynamic-form CRUD tests |
| Collection tasks | Swagger and controller contracts exist, but there is no full task CRUD semantic suite | Partial | Add create/list/execute/result tests with deterministic task payloads |
| Certificates and Blob | Certificate scope is tested. Blob storage uses external storage and is excluded from this CI matrix | Certificate covered, Blob excluded | Add a separately approved real storage environment |
| Captcha, email and AI | Excluded by user decision from integration and CI | Excluded | Keep only contract or controller unit tests |
| Release package upload/download | External package storage is excluded from this integration and CI matrix | Excluded | Add a separately approved real package storage environment |

## Current unimplemented or unresolved items

- The frontend account delete call has no matching `AccountController` delete action.
- Dictionary, dynamic-form and collection-task semantic API suites remain to be added.
- Dashboard and metrics response schemas have only partial assertions.
- SonnetDB lease, SonnetMQ recovery, embedded storage and component initialization tests still use specialized internal fixtures because their assertions depend on SndbMqClient, embedded paths or fault-injection interceptors.
