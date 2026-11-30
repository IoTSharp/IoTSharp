# ZPS

This deployment uses PostgreSQL for telemetry in a single table or sharded tables.

```console
dotnet tools/RepositoryOps.cs -- deploy zeromq_sharding upgrade
dotnet tools/RepositoryOps.cs -- deploy zeromq_sharding logs iotsharp
dotnet tools/RepositoryOps.cs -- deploy zeromq_sharding login iotsharp
```

