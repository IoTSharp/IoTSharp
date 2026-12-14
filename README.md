<p align="left">
  <a href="https://iotsharp.net/">
    <img src="docs/static/img/logo_white.svg" width="360px" alt="IoTSharp logo" />
  </a>
</p>

# IoTSharp

[English](README.md) | [Chinese](README.zh.md) | [Türkçe](README.tr.md)

[![License](https://img.shields.io/github/license/IoTSharp/IoTSharp.svg)](LICENSE)
[![.NET build](https://github.com/IoTSharp/IoTSharp/actions/workflows/dotnet-build.yml/badge.svg)](https://github.com/IoTSharp/IoTSharp/actions/workflows/dotnet-build.yml)
[![Docs deploy](https://github.com/IoTSharp/IoTSharp/actions/workflows/docs-deploy.yml/badge.svg)](https://github.com/IoTSharp/IoTSharp/actions/workflows/docs-deploy.yml)
[![Release binaries](https://github.com/IoTSharp/IoTSharp/actions/workflows/dotnet-publish.yml/badge.svg)](https://github.com/IoTSharp/IoTSharp/actions/workflows/dotnet-publish.yml)
[![NuGet packages](https://github.com/IoTSharp/IoTSharp/actions/workflows/pack-nupkg.yml/badge.svg)](https://github.com/IoTSharp/IoTSharp/actions/workflows/pack-nupkg.yml)
[![Docker images](https://github.com/IoTSharp/IoTSharp/actions/workflows/docker-release.yml/badge.svg)](https://github.com/IoTSharp/IoTSharp/actions/workflows/docker-release.yml)
![Docker Pulls](https://img.shields.io/docker/pulls/maikebing/iotsharp)
![GitHub all releases](https://img.shields.io/github/downloads/IoTSharp/IoTSharp/total)

IoTSharp is an open-source industrial IoT platform for device access, telemetry collection, rule-chain processing, visualization, multi-tenant operations, and product delivery.

## Online demo and testing accounts

- Demo: <https://iotsharp.online/#/login>
- Username: `demo@iotsharp.online`
- Password: `P@ssw0rd`

Only the shared demo account has its username and password restored every 30 minutes. **Regular registered accounts can be used to test the service. Their accounts, passwords, and business data are not reset and are retained long term.** [Register a testing account](https://iotsharp.online/#/signup).

## 🚀 Overview

IoTSharp brings together the core building blocks needed to run an IoT platform in production:

- Device and gateway connectivity with HTTP, MQTT, CoAP, and extensible protocol integration.
- Telemetry, attributes, alarms, products, assets, and tenant-aware management models.
- Rule-chain driven processing for transformation, notification, automation, and business actions.
- Relational and time-series storage options for different deployment and scaling needs.
- Multiple delivery modes including Docker, Windows service, Linux service, installer flows, and release artifacts.
- The roadmap now also treats AI workbench, MCP tools, and agent-assisted operations as a cross-cutting capability for collection, rules, and release workflows.
- Planned: [Ontology Engineering application track](ROADMAP.md#ontology-engineering) for equipment, alarms, and maintenance records, with optional Sezika-assisted candidate decisions. Implementation and domain validation remain pending.

The current main application targets `.NET 10`, and the web console is maintained as an IoTSharp-branded Vue 3 application.

## 🧱 Product Matrix (Cloud-Edge-Device)

IoTSharp is not a single platform application but an open-source product matrix covering three layers plus an AI foundation:

| Layer | Project | Description |
| --- | --- | --- |
| Platform | [IoTSharp](https://github.com/IoTSharp/IoTSharp) (this repo) | Control plane for device access, telemetry, rule chains, multi-tenancy, EdgeNode management, and release operations |
| Edge | [IoTEdge](https://github.com/IoTSharp/IoTEdge) | Edge gateway runtime: single-host executable with a local management UI, built-in Modbus, OPC UA, and mainstream PLC collection drivers plus script-based transformation; integrates with the platform for registration, heartbeat, capability reporting, collection-config rollout, and task receipts |
| Device | [IoTEmbedded](https://github.com/IoTSharp/IoTEmbedded) | Embedded device runtime for MCU/RTOS targets: firmware-level runtime with a built-in BASIC script engine, Modbus RTU, and MQTT access, supporting dual-slot script storage with failure rollback |
| AI foundation | [Tomur](https://github.com/IoTSharp/Tomur) | Local model runtime: hosts the platform's AI capabilities in offline/intranet environments, with GGUF LLM, speech, image, and OCR multimodal inference behind OpenAI-compatible APIs, deployable as a single file |

All layers are open source and independently usable, and together they form an end-to-end industrial collection and operations solution; in offline or intranet scenarios, combining SonnetDB and Tomur enables a fully functional deployment with zero external dependencies.

## 🧭 Quick Start

### 🖥️ Five-minute SonnetDB profile

For a first local run, the default path is the SonnetDB profile. It starts IoTSharp with SonnetDB as the single data dependency for relational data, telemetry, cache, object storage, and the platform event queue:

```bash
docker compose -f docker-compose.sonnetdb.yml up -d
```

Then open `http://localhost:2927` and complete the Installer initialization.

This profile uses `ASPNETCORE_ENVIRONMENT=SonnetDB` and mounts `appsettings.SonnetDB.json`. The traditional PostgreSQL / TimescaleDB Docker compose remains available for compatibility and production topology validation, but SonnetDB is the recommended quick-start entry.

IoTSharp consumes SonnetDB through the published `5.0.0` NuGet packages and the `iotsharp/sonnetdb:5.0.0` container image. Package versions are managed in `Directory.Packages.props`; `SONNETDB_IMAGE` can override the deployment image. A SonnetDB source checkout is not required. The remaining `IoTSharp.Data.JsonDB` submodule is initialized with `git submodule update --init IoTSharp.Data.JsonDB`.

### 🖥️ Run IoTSharp locally

The recommended documentation entry points are:

- Quick start: <https://iotsharp.net/guide/getting-started/>
- Deployment guide: <https://iotsharp.net/guide/deployment/>
- Product docs: <https://iotsharp.net/docs/intro>
- Installation options: <https://iotsharp.net/docs/getting-started/installation-options>
- One-click deploy (single container with SQLite): [Deploy with ZopDay](https://zop.dev/zopday/app/deploy?image=maikebing/iotsharp:latest&name=iotsharp&port=8080&env=DataBase%3DSqlite&env=ConnectionStrings__IoTSharp%3DData%20Source%3D%2Ftmp%2FIoTSharp.db&env=ConnectionStrings__TelemetryStorage%3DData%20Source%3D%2Ftmp%2FTelemetryStorage.db&env=TelemetryStorage%3DSharding&env=EventBusStore%3DInMemory&env=EventBusMQ%3DInMemory&env=EventBus%3DCAP&utm_source=github&utm_medium=one_click&utm_content=IoTSharp) to managed ZopCloud or to your own AWS or GCP account

For frontend development, the current local dev server default is:

- Frontend: `http://localhost:27915`
 

## 📚 Documentation

- Chinese README: [README.zh.md](README.zh.md)
- Turkish README: [README.tr.md](README.tr.md)
- Roadmap: [ROADMAP.md](ROADMAP.md)
- Native desktop and mobile clients and the mini-program roadmap: [IoTSharp Client](ROADMAP.md#iotsharp-client)
- Changelog: [CHANGELOG.md](CHANGELOG.md)

## 🤝 Contributing

Contributions are welcome through issues and pull requests:

- Pull requests: <https://github.com/IoTSharp/IoTSharp/pulls>
- Issues: <https://github.com/IoTSharp/IoTSharp/issues>

Before contributing, please review the codebase structure, related documentation, and the current release/distribution direction in the docs site.

## 💬 Community Support

If you need help using or deploying IoTSharp, community channels are available in the docs and community materials:

- GitHub: <https://github.com/IoTSharp/IoTSharp>
- Gitee: <https://gitee.com/IoTSharp/IoTSharp>
- Official site: <https://iotsharp.net>

![微信群](docs/static/img/qyqun.jpg)


## ❤️ Donation

IoTSharp is released under the Apache 2.0 license. If you would like to support the project, you can back it through:

- OpenCollective: <https://opencollective.com/IoTSharp>
- Afdian: <https://afdian.net/a/maikebing>
- Backers list: [BACKERS.md](BACKERS.md)

## ✨ Blessing

- May you do good and not evil.
- May you find forgiveness for yourself and forgive others.
- May you share freely, never taking more than you give.
