# RMI
Using RabbitMQ as the event bus, MongoDB for message storage, and InfluxDB for telemetry.

从仓库根目录使用 .NET 10 SDK 执行运维命令。`upgrade` 拉取镜像、启动服务并初始化 `dbrs`，已初始化时检查副本集状态。

```console
dotnet tools/RepositoryOps.cs -- deploy rabbit_mongo_influx upgrade
dotnet tools/RepositoryOps.cs -- deploy rabbit_mongo_influx logs iotsharp
dotnet tools/RepositoryOps.cs -- deploy rabbit_mongo_influx login iotsharp
```
