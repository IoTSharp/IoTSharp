#  ZPT
Using ZeroMQ as the event bus, PostgreSQL for message storage, and TDengine for telemetry.

```console
dotnet tools/RepositoryOps.cs -- deploy zeromq_taos upgrade
dotnet tools/RepositoryOps.cs -- deploy zeromq_taos logs iotsharp
dotnet tools/RepositoryOps.cs -- deploy zeromq_taos login iotsharp
```
