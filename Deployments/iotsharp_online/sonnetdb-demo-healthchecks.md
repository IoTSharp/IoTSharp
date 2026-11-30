# SonnetDB 演示实例心跳

演示站上的 `sonnetdb-demo-healthchecks.timer` 每五分钟启动一次检查。C# Native AOT 程序读取本机 SonnetDB 的 `http://127.0.0.1:35080/healthz/ready`，要求关系表预热、Segment 存储可写和 WAL 可写全部通过。`DotNetDiag.HealthChecks.Publisher.HealthchecksIO` 负责选择成功或 `/fail` 地址并验证接收端的 `OK` 回执。可选 Copilot 供应商的状态独立于数据库存储心跳。

在与演示站兼容的 Linux x64 环境中，使用 .NET 10 SDK、Clang 和 zlib 开发库编译。

```console
dotnet publish Deployments/iotsharp_online/SonnetDbDemoHealthChecks -c Release -r linux-x64 -o publish/sonnetdb-demo-healthchecks
```

## 安装

1. 安装发布目录中的可执行文件 `sonnetdb-demo-healthchecks` 到 `/usr/local/libexec/`，将同名的 `.service` 和 `.timer` 安装到 `/etc/systemd/system/`。
2. 将 SonnetDB 检查的 HTTPS Ping URL 单独写入 `/etc/iotsharp/sonnetdb-demo-healthchecks.url`，所有者为 `root:root`，权限为 `0600`。systemd 使用 `LoadCredential` 向检查进程提供此地址。
3. 运行 `systemctl daemon-reload` 和 `systemctl enable --now sonnetdb-demo-healthchecks.timer`。
4. 使用 `systemctl list-timers sonnetdb-demo-healthchecks.timer` 查看调度。使用 `journalctl -u sonnetdb-demo-healthchecks.service -n 10` 检查接收回执，并在 Healthchecks.Cloud 打开对应检查的事件记录。

程序退出码 `0` 表示成功心跳获确认，`1` 表示故障心跳获确认，`2` 表示凭据不可用或接收端未确认。

Healthchecks.Cloud 的漏报周期应覆盖五分钟的检查周期及预期调度延迟。需要停用时运行 `systemctl disable --now sonnetdb-demo-healthchecks.timer`。
