#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using EdgeCapabilityDto = IoTSharp.Contracts.EdgeCapabilityDto;
using EdgeCapabilityReportDto = IoTSharp.Contracts.EdgeCapabilityReportDto;
using EdgeHeartbeatDto = IoTSharp.Contracts.EdgeHeartbeatDto;
using EdgeNodeDto = IoTSharp.Contracts.EdgeNodeDto;
using EdgeRegistrationDto = IoTSharp.Contracts.EdgeRegistrationDto;
using EdgeRegistrationResultDto = IoTSharp.Contracts.EdgeRegistrationResultDto;
using EdgeRuntimeStatusDto = IoTSharp.Contracts.EdgeRuntimeStatusDto;
using EdgeTaskAddressDto = IoTSharp.Contracts.EdgeTaskAddressDto;
using EdgeTaskCapabilityDto = IoTSharp.Contracts.EdgeTaskCapabilityDto;
using EdgeTaskReceiptDto = IoTSharp.Contracts.EdgeTaskReceiptDto;
using EdgeTaskRequestDto = IoTSharp.Contracts.EdgeTaskRequestDto;
using EdgeTaskStatus = IoTSharp.Contracts.EdgeTaskStatus;
using EdgeTaskTargetType = IoTSharp.Contracts.EdgeTaskTargetType;
using EdgeTaskType = IoTSharp.Contracts.EdgeTaskType;

namespace IoTSharp.Test;

/// <summary>集中验证 IoTSharpBusinessTestSuite 相关的测试行为。</summary>
public abstract class IoTSharpBusinessTestSuite<TFixture>
    where TFixture : AppInstance
{
    /// <summary>验证 IoTSharpBusinessTestSuite 对应的测试场景。</summary>
    protected IoTSharpBusinessTestSuite(TFixture fixture)
    {
        Fixture = fixture;
    }

    protected TFixture Fixture { get; }

    /// <summary>验证 AssertAppIsInstalledAsync 对应的测试条件和结果。</summary>
    [Fact]
    public Task AppIsInstalled() => Fixture.AssertAppIsInstalledAsync();

    /// <summary>验证 AssertAppAccountLoginAsync 对应的测试条件和结果。</summary>
    [Fact]
    public Task AppAccountLogin() => Fixture.AssertAppAccountLoginAsync();

    /// <summary>验证 Devices_CanCreateReadUpdateAndDelete 对应的测试场景。</summary>
    [Fact]
    public async Task Devices_CanCreateReadUpdateAndDelete()
    {
        using var client = Fixture.CreateClient();
        var created = await Fixture.CreateDeviceAsync(client, $"device-crud-{Guid.NewGuid():N}");
        var device = created.Data!;

        var detail = await Fixture.GetDeviceDetailAsync(client, device.Id);
        Assert.Equal(device.Id, detail.Data!.Id);
        Assert.Equal(device.Name, detail.Data.Name);
        Assert.False(string.IsNullOrWhiteSpace(detail.Data.IdentityId));

        var updatedName = $"{device.Name}-updated";
        var put = await client.PutAsJsonAsync($"/api/Devices/{device.Id}", new DevicePutDto
        {
            Id = device.Id,
            Name = updatedName,
            DeviceType = DeviceType.Device,
            Timeout = 45,
            IdentityType = IdentityType.AccessToken
        });
        var putResult = await ReadApiResultAsync<bool>(put);
        Assert.NotNull(putResult);
        Assert.Equal((int)ApiCode.Success, putResult!.Code);
        Assert.True(putResult.Data);

        var afterUpdate = await Fixture.GetDeviceDetailAsync(client, device.Id);
        Assert.Equal(updatedName, afterUpdate.Data!.Name);
        Assert.Equal(45, afterUpdate.Data.Timeout);

        var delete = await client.DeleteAsync($"/api/Devices/{device.Id}");
        var deleteResult = await ReadApiResultAsync<bool>(delete);
        Assert.NotNull(deleteResult);
        Assert.Equal((int)ApiCode.Success, deleteResult!.Code);
        Assert.True(deleteResult.Data);
    }

    /// <summary>验证 Devices_CreatedFromProductKeyHaveManageableIdentity 对应的测试场景。</summary>
    [Fact]
    public async Task Devices_CreatedFromProductKeyHaveManageableIdentity()
    {
        using var client = Fixture.CreateClient();
        await Fixture.AuthorizeClientAsync(client);

        var productName = $"product-key-{Guid.NewGuid():N}";
        var ProductToken = $"pk-{Guid.NewGuid():N}";
        var saveProduct = await client.PostAsJsonAsync("/api/Products/Save", new ProductAddDto
        {
            Name = productName,
            Description = "product key identity test",
            ProductToken = ProductToken,
            DefaultDeviceType = DeviceType.Device,
            DefaultIdentityType = IdentityType.ProductToken,
            DefaultTimeout = 30,
            GatewayConfiguration = string.Empty
        });
        var saved = await ReadApiResultAsync<bool>(saveProduct);
        Assert.Equal((int)ApiCode.Success, saved.Code);

        var listed = await GetApiResultAsync<PagedData<ProductDto>>(client,
            $"/api/Products/List?offset=0&limit=10&name={Uri.EscapeDataString(productName)}");
        var product = Assert.Single(listed.Data!.rows, p => p.Name == productName);

        var deviceName = $"product-device-{Guid.NewGuid():N}";
        var created = await client.PostAsJsonAsync($"/api/Devices/product/{product.Id}", new DevicePostProductDto
        {
            Name = deviceName
        });
        var createdDevice = await ReadApiResultAsync<Device>(created);
        Assert.Equal((int)ApiCode.Success, createdDevice.Code);

        var detail = await Fixture.GetDeviceDetailAsync(client, createdDevice.Data!.Id);
        Assert.Equal(IdentityType.ProductToken, detail.Data!.IdentityType);
        Assert.Equal(deviceName, detail.Data.IdentityId);
        Assert.Equal(ProductToken, detail.Data.IdentityValue);
    }

    /// <summary>验证 ProductAndAssetBindings_PreserveDeviceBusinessContext 对应的测试场景。</summary>
    [Fact]
    public async Task ProductAndAssetBindings_PreserveDeviceBusinessContext()
    {
        using var client = Fixture.CreateClient();
        await Fixture.AuthorizeClientAsync(client);

        var productName = $"binding-product-{Guid.NewGuid():N}";
        var saveProduct = await client.PostAsJsonAsync("/api/Products/Save", new ProductAddDto
        {
            Name = productName,
            ProductToken = $"binding-{Guid.NewGuid():N}",
            DefaultDeviceType = DeviceType.Device,
            DefaultIdentityType = IdentityType.AccessToken,
            DefaultTimeout = 30,
            GatewayConfiguration = string.Empty
        });
        var savedProduct = await ReadApiResultAsync<bool>(saveProduct);
        Assert.Equal((int)ApiCode.Success, savedProduct.Code);

        var products = await GetApiResultAsync<PagedData<ProductDto>>(client,
            $"/api/Products/List?offset=0&limit=20&name={Uri.EscapeDataString(productName)}");
        var product = Assert.Single(products.Data!.rows, item => item.Name == productName);

        var createdDevice = await client.PostAsJsonAsync("/api/Devices", new DevicePostDto
        {
            Name = $"binding-device-{Guid.NewGuid():N}",
            DeviceType = DeviceType.Device,
            IdentityType = IdentityType.AccessToken,
            Timeout = 30,
            ProductId = product.Id
        });
        var deviceResult = await ReadApiResultAsync<Device>(createdDevice);
        Assert.Equal((int)ApiCode.Success, deviceResult.Code);
        var deviceId = deviceResult.Data!.Id;

        var deviceDetail = await Fixture.GetDeviceDetailAsync(client, deviceId);
        Assert.Equal(product.Id, deviceDetail.Data!.ProductId);
        Assert.Equal(productName, deviceDetail.Data.ProductName);

        var assetName = $"binding-asset-{Guid.NewGuid():N}";
        var savedAssetResponse = await client.PostAsJsonAsync("/api/Asset/Save", new AssetAddDto
        {
            Name = assetName,
            AssetType = "station",
            Description = "device business context",
            BusinessOwnerReference = "operations-owner",
            MaintenanceOwnerReference = "operations-maintainer",
            MaintenancePolicy = "scheduled"
        });
        var savedAsset = await ReadApiResultAsync<bool>(savedAssetResponse);
        Assert.Equal((int)ApiCode.Success, savedAsset.Code);

        var assets = await GetApiResultAsync<PagedData<AssetDto>>(client,
            $"/api/Asset/List?offset=0&limit=20&name={Uri.EscapeDataString(assetName)}");
        var asset = Assert.Single(assets.Data!.rows, item => item.Name == assetName);
        Assert.Equal("operations-owner", asset.BusinessOwnerReference);

        var childAssetName = $"binding-child-asset-{Guid.NewGuid():N}";
        var savedChildAssetResponse = await client.PostAsJsonAsync("/api/Asset/Save", new AssetAddDto
        {
            Name = childAssetName,
            AssetType = "lane",
            Description = "child business context",
            ParentAssetId = asset.Id,
            BusinessOwnerReference = "lane-owner",
            MaintenanceOwnerReference = "lane-maintainer",
            MaintenancePolicy = "inspect-before-release"
        });
        var savedChildAsset = await ReadApiResultAsync<bool>(savedChildAssetResponse);
        Assert.Equal((int)ApiCode.Success, savedChildAsset.Code);

        var childAssets = await GetApiResultAsync<PagedData<AssetDto>>(client,
            $"/api/Asset/List?offset=0&limit=20&parentAssetId={asset.Id}");
        var childAsset = Assert.Single(childAssets.Data!.rows, item => item.Name == childAssetName);
        Assert.Equal(asset.Id, childAsset.ParentAssetId);
        Assert.Equal("lane-maintainer", childAsset.MaintenanceOwnerReference);

        var directBindResponse = await client.PostAsJsonAsync("/api/Asset/BindDevice", new AssetDeviceBindingDto
        {
            AssetId = childAsset.Id,
            DeviceId = deviceId
        });
        var directBind = await ReadApiResultAsync<bool>(directBindResponse);
        Assert.Equal((int)ApiCode.Success, directBind.Code);
        Assert.True(directBind.Data);

        var boundDetail = await Fixture.GetDeviceDetailAsync(client, deviceId);
        Assert.Equal(childAsset.Id, boundDetail.Data!.AssetId);
        Assert.Equal(childAssetName, boundDetail.Data.AssetName);
        Assert.Equal(DeviceDataFreshness.Unknown, boundDetail.Data.State.DataFreshness);
        Assert.Equal(DeviceFunctionalState.Unknown, boundDetail.Data.State.FunctionalState);
        Assert.True(DeviceStateContractValidation.TryValidate(boundDetail.Data.State, out var stateError), stateError);

        var directUnbind = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/Asset/RemoveDevice")
        {
            Content = JsonContent.Create(new ModelAssetDevice { AssetId = childAsset.Id, Deviceid = deviceId })
        });
        var directUnbindResult = await ReadApiResultAsync<bool>(directUnbind);
        Assert.Equal((int)ApiCode.Success, directUnbindResult.Code);
        Assert.True(directUnbindResult.Data);
        var afterDirectUnbind = await Fixture.GetDeviceDetailAsync(client, deviceId);
        Assert.Null(afterDirectUnbind.Data!.AssetId);

        var emptyBindingResponse = await client.PostAsJsonAsync("/api/Asset/addDevice", new ModelAddAssetDevice
        {
            AssetId = asset.Id,
            Deviceid = deviceId
        });
        var emptyBinding = await ReadApiResultAsync<bool>(emptyBindingResponse);
        Assert.Equal((int)ApiCode.InValidData, emptyBinding.Code);
        Assert.False(emptyBinding.Data);

        var blankBindingResponse = await client.PostAsJsonAsync("/api/Asset/addDevice", new ModelAddAssetDevice
        {
            AssetId = asset.Id,
            Deviceid = deviceId,
            Attrs = [],
            Temps = [new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "  " }]
        });
        var blankBinding = await ReadApiResultAsync<bool>(blankBindingResponse);
        Assert.Equal((int)ApiCode.InValidData, blankBinding.Code);
        Assert.False(blankBinding.Data);

        var beforeBinding = await GetApiResultAsync<PagedData<AssetRelation>>(client,
            $"/api/Asset/AssetRelations?assetid={asset.Id}");
        Assert.Equal(0, beforeBinding.Data!.total);

        var addRelation = await client.PostAsJsonAsync("/api/Asset/addDevice", new ModelAddAssetDevice
        {
            AssetId = asset.Id,
            Deviceid = deviceId,
            Attrs =
            [
                new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "temperature", Name = "Temperature" },
                new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "temperature", Name = "Duplicate" }
            ],
            Temps =
            [
                new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "temperature", Name = "Temperature" }
            ]
        });
        var addResult = await ReadApiResultAsync<bool>(addRelation);
        Assert.Equal((int)ApiCode.Success, addResult.Code);

        var relations = await GetApiResultAsync<PagedData<AssetRelation>>(client,
            $"/api/Asset/AssetRelations?assetid={asset.Id}");
        Assert.Equal(2, relations.Data!.total);
        Assert.All(relations.Data.rows, relation => Assert.Equal(asset.Id, relation.AssetId));

        var remove = await client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/Asset/RemoveDevice")
        {
            Content = JsonContent.Create(new ModelAssetDevice { AssetId = asset.Id, Deviceid = deviceId })
        });
        var removeResult = await ReadApiResultAsync<bool>(remove);
        Assert.Equal((int)ApiCode.Success, removeResult.Code);

        var afterRemove = await GetApiResultAsync<PagedData<AssetRelation>>(client,
            $"/api/Asset/AssetRelations?assetid={asset.Id}");
        Assert.Equal(0, afterRemove.Data!.total);
    }

    /// <summary>
    /// 验证资产关系读取只返回当前租户和客户中仍然存在的设备绑定。
    /// </summary>
    [Fact]
    public async Task AssetRelations_HideOrphanedDeviceBindings()
    {
        using var client = Fixture.CreateClient();
        var device = await Fixture.CreateDeviceAsync(client, $"asset-orphan-device-{Guid.NewGuid():N}");
        var deletedDevice = await Fixture.CreateDeviceAsync(client, $"asset-deleted-device-{Guid.NewGuid():N}");
        var assetName = $"asset-orphan-{Guid.NewGuid():N}";
        var savedAssetResponse = await client.PostAsJsonAsync("/api/Asset/Save", new AssetAddDto
        {
            Name = assetName,
            AssetType = "station",
            Description = "orphan relation contract"
        });
        var savedAsset = await ReadApiResultAsync<bool>(savedAssetResponse);
        Assert.Equal((int)ApiCode.Success, savedAsset.Code);

        var assets = await GetApiResultAsync<PagedData<AssetDto>>(client,
            $"/api/Asset/List?offset=0&limit=20&name={Uri.EscapeDataString(assetName)}");
        var asset = Assert.Single(assets.Data!.rows, item => item.Name == assetName);

        var addRelation = await client.PostAsJsonAsync("/api/Asset/addDevice", new ModelAddAssetDevice
        {
            AssetId = asset.Id,
            Deviceid = device.Data!.Id,
            Temps = [new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "temperature" }]
        });
        var addResult = await ReadApiResultAsync<bool>(addRelation);
        Assert.Equal((int)ApiCode.Success, addResult.Code);

        var addDeletedRelation = await client.PostAsJsonAsync("/api/Asset/addDevice", new ModelAddAssetDevice
        {
            AssetId = asset.Id,
            Deviceid = deletedDevice.Data!.Id,
            Temps = [new ModelAddAssetDevice.ModelAddAssetDeviceItem { keyName = "pressure" }]
        });
        var addDeletedResult = await ReadApiResultAsync<bool>(addDeletedRelation);
        Assert.Equal((int)ApiCode.Success, addDeletedResult.Code);

        using (var scope = Fixture.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var deleted = await dbContext.Device.SingleAsync(item => item.Id == deletedDevice.Data!.Id);
            deleted.Deleted = true;
            await dbContext.SaveChangesAsync();
        }

        var relations = await GetApiResultAsync<PagedData<AssetRelation>>(client,
            $"/api/Asset/AssetRelations?assetid={asset.Id}");
        Assert.Equal(1, relations.Data!.total);
        Assert.Equal(device.Data.Id, Assert.Single(relations.Data.rows).DeviceId);
    }

    /// <summary>验证 Telemetry_HttpIngestStoresLatestAndHistory 对应的测试场景。</summary>
    [Fact]
    public async Task Telemetry_HttpIngestStoresLatestAndHistory()
    {
        using var client = Fixture.CreateClient();
        var created = await Fixture.CreateDeviceAsync(client, $"telemetry-{Guid.NewGuid():N}");
        var deviceId = created.Data!.Id;
        var token = await Fixture.GetDeviceAccessTokenAsync(client, deviceId);

        var response = await client.PostAsJsonAsync($"/api/Devices/{token}/Telemetry", new Dictionary<string, object>
        {
            ["temperature"] = 22.5,
            ["humidity"] = 61
        });
        var ingest = await ReadApiResultAsync<Dictionary<string, string>>(response);
        Assert.NotNull(ingest);
        Assert.Equal((int)ApiCode.Success, ingest!.Code);

        var latest = await WaitForTelemetryLatestAsync(client, deviceId, "temperature,humidity");
        Assert.Contains(latest, x => x.KeyName == "temperature" && ToDouble(x.Value) == 22.5);
        Assert.Contains(latest, x => x.KeyName == "humidity" && ToDouble(x.Value) == 61);

        var historyResponse = await GetApiResultAsync<List<TelemetryDataDto>>(client,
            $"/api/Devices/{deviceId}/TelemetryData/temperature/{Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(-5).ToString("O"))}/{Uri.EscapeDataString(DateTime.UtcNow.AddMinutes(5).ToString("O"))}");

        Assert.NotNull(historyResponse);
        Assert.Equal((int)ApiCode.Success, historyResponse!.Code);
        Assert.NotNull(historyResponse.Data);
        Assert.Contains(historyResponse.Data, x => x.KeyName == "temperature" && ToDouble(x.Value) == 22.5);
    }

    /// <summary>验证 EdgeRuntime_CanRegisterHeartbeatReportCapabilitiesAndPullCollectionConfig 对应的测试场景。</summary>
    [Fact]
    public async Task EdgeRuntime_CanRegisterHeartbeatReportCapabilitiesAndPullCollectionConfig()
    {
        using var client = Fixture.CreateClient();
        using var runtime = Fixture.CreateClient();
        var gatewayName = $"edge-{Guid.NewGuid():N}";
        var created = await Fixture.CreateDeviceAsync(client, gatewayName, DeviceType.Gateway);
        var deviceId = created.Data!.Id;
        var identity = await GetApiResultAsync<DeviceIdentity>(client, $"/api/Devices/{deviceId}/Identity");
        Assert.Equal((int)ApiCode.Success, identity.Code);
        Assert.Equal(IdentityType.AccessToken, identity.Data!.IdentityType);
        var token = identity.Data.IdentityId;
        Assert.False(string.IsNullOrWhiteSpace(token));
        var instanceId = Guid.NewGuid().ToString("N");

        using var register = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Register", new EdgeRegistrationDto
        {
            RuntimeType = "iotedge-csharp-aot",
            RuntimeName = "test-edge",
            Version = "1.0.0-test",
            InstanceId = instanceId,
            Platform = "test",
            HostName = "test-host",
            IpAddress = "127.0.0.1",
            Metadata = new Dictionary<string, string> { ["profile"] = Fixture.Profile?.Name ?? "unknown" }
        });
        var registerResult = await ReadApiResultAsync<EdgeRegistrationResultDto>(register);
        Assert.NotNull(registerResult);
        Assert.Equal((int)ApiCode.Success, registerResult!.Code);
        Assert.Equal(deviceId, registerResult.Data!.DeviceId);
        Assert.Equal(deviceId, registerResult.Data.EdgeNodeId);
        Assert.Equal(deviceId, registerResult.Data.GatewayId);

        using var heartbeat = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Heartbeat", new EdgeHeartbeatDto
        {
            Status = "Running",
            Healthy = true,
            UptimeSeconds = 123,
            IpAddress = "127.0.0.2",
            Metrics = new Dictionary<string, object> { ["cpu"] = 0.25 }
        });
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<object>(heartbeat)).Code);

        using var capabilities = await runtime.PostAsJsonAsync($"/api/Edge/{token}/Capabilities", new EdgeCapabilityReportDto
        {
            ContractVersion = EdgeNodeContractVersions.EdgeCapabilityV1,
            Protocols = ["modbus"],
            SupportedProtocols = [CollectionProtocolType.Modbus],
            SupportedPointTypes = ["holding-register"],
            SupportedTransforms = [CollectionTransformType.Scale],
            SupportedReportTriggers = [ReportTriggerType.OnChange],
            Features = ["collection"],
            Tasks = [nameof(EdgeTaskType.HealthProbe)],
            TaskCapabilities =
            [
                new EdgeTaskCapabilityDto
                {
                    TaskType = nameof(EdgeTaskType.HealthProbe),
                    ContractVersion = EdgeNodeContractVersions.EdgeTaskV1,
                    SupportsProgress = false
                }
            ],
            CompatibleContracts =
            [
                new EdgeContractCompatibilityDto
                {
                    ContractName = "edge-task",
                    ContractVersion = EdgeNodeContractVersions.EdgeTaskV1
                }
            ],
            Metadata = new Dictionary<string, object> { ["driver"] = "test" }
        });
        Assert.Equal((int)ApiCode.Success, (await ReadApiResultAsync<object>(capabilities)).Code);

        await Fixture.AuthorizeClientAsync(client);
        var listed = await GetApiResultAsync<PagedData<EdgeNodeDto>>(client, $"/api/Edge?name={gatewayName}&limit=10");
        Assert.NotNull(listed);
        Assert.Equal((int)ApiCode.Success, listed!.Code);
        Assert.NotNull(listed.Data);
        var edgeRow = Assert.Single(listed.Data!.rows, x => x.Id == deviceId);
        Assert.Equal("Running", edgeRow.Status);
        Assert.True(edgeRow.Healthy);
        Assert.Null(edgeRow.AccessToken);
        Assert.Equal("Running", edgeRow.RuntimeStatus.Status);
        Assert.True(edgeRow.RuntimeStatus.Healthy);
        Assert.Equal(EdgeNodeContractVersions.EdgeCapabilityV1, edgeRow.Capability.ContractVersion);
        Assert.Contains("modbus", edgeRow.Capability.Protocols);
        Assert.Contains(CollectionProtocolType.Modbus, edgeRow.Capability.SupportedProtocols);
        Assert.Contains("holding-register", edgeRow.Capability.SupportedPointTypes);
        Assert.Contains(CollectionTransformType.Scale, edgeRow.Capability.SupportedTransforms);
        Assert.Contains(edgeRow.Capability.TaskCapabilities, task => task.TaskType == nameof(EdgeTaskType.HealthProbe));

        var runtimeStatus = await GetApiResultAsync<EdgeRuntimeStatusDto>(client, $"/api/Edge/{deviceId}/RuntimeStatus");
        Assert.NotNull(runtimeStatus);
        Assert.Equal((int)ApiCode.Success, runtimeStatus!.Code);
        Assert.NotNull(runtimeStatus.Data);
        Assert.Equal(deviceId, runtimeStatus.Data!.EdgeNodeId);
        Assert.Equal(deviceId, runtimeStatus.Data.GatewayId);
        Assert.Equal(instanceId, runtimeStatus.Data.InstanceId);
        Assert.Equal("iotedge-csharp-aot", runtimeStatus.Data.RuntimeType);
        Assert.Equal("test-edge", runtimeStatus.Data.RuntimeName);
        Assert.Equal("1.0.0-test", runtimeStatus.Data.Version);
        Assert.Equal("test-host", runtimeStatus.Data.HostName);
        Assert.Equal("Running", runtimeStatus.Data.Status);
        Assert.Equal("127.0.0.2", runtimeStatus.Data.IpAddress);
        Assert.True(runtimeStatus.Data.Healthy);
        Assert.Equal(123, runtimeStatus.Data.UptimeSeconds);
        Assert.Equal(0.25, ToDouble(runtimeStatus.Data.Metrics["cpu"]));
        Assert.NotNull(runtimeStatus.Data.LastRegistrationDateTime);
        Assert.NotNull(runtimeStatus.Data.LastHeartbeatDateTime);
        Assert.True(runtimeStatus.Data.LastHeartbeatDateTime >= runtimeStatus.Data.LastRegistrationDateTime);
        Assert.Equal(runtimeStatus.Data.LastHeartbeatDateTime, edgeRow.RuntimeStatus.LastHeartbeatDateTime);
        Assert.Equal(instanceId, edgeRow.RuntimeStatus.InstanceId);

        var capability = await GetApiResultAsync<EdgeCapabilityDto>(client, $"/api/Edge/{deviceId}/Capability");
        Assert.NotNull(capability);
        Assert.Equal((int)ApiCode.Success, capability!.Code);
        Assert.NotNull(capability.Data);
        Assert.Equal(deviceId, capability.Data!.EdgeNodeId);
        Assert.Equal(deviceId, capability.Data.GatewayId);
        Assert.Equal(instanceId, capability.Data.InstanceId);
        Assert.Equal(EdgeNodeContractVersions.EdgeCapabilityV1, capability.Data.ContractVersion);
        Assert.Contains("collection", capability.Data.Features);
        Assert.Contains(ReportTriggerType.OnChange, capability.Data.SupportedReportTriggers);
        var taskCapability = Assert.Single(capability.Data.TaskCapabilities,
            item => item.TaskType == nameof(EdgeTaskType.HealthProbe));
        Assert.Equal(EdgeNodeContractVersions.EdgeTaskV1, taskCapability.ContractVersion);
        Assert.False(taskCapability.SupportsProgress);
        Assert.Contains(capability.Data.CompatibleContracts, contract => contract.ContractVersion == EdgeNodeContractVersions.EdgeTaskV1);

        var detail = await GetApiResultAsync<EdgeNodeDto>(client, $"/api/Edge/{deviceId}");
        Assert.Equal((int)ApiCode.Success, detail.Code);
        Assert.Null(detail.Data!.AccessToken);
        Assert.Equal(edgeRow.GatewayId, detail.Data.GatewayId);
        Assert.Equal(instanceId, detail.Data.RuntimeStatus.InstanceId);
        Assert.Equal(capability.Data.ContractVersion, detail.Data.Capability.ContractVersion);

        var templateId = Guid.NewGuid();
        var saveConfig = await client.PutAsJsonAsync($"/api/Edge/{deviceId}/CollectionConfig", new EdgeCollectionConfigurationUpdateDto
        {
            SourceType = "ProductCollectionTemplate",
            SourceId = templateId.ToString("D"),
            SourceVersion = "7",
            SourceMetadata = new Dictionary<string, object>
            {
                ["templateKey"] = "boiler-modbus-template",
                ["productId"] = Guid.NewGuid().ToString("D")
            },
            Tasks =
            [
                new CollectionTaskDto
                {
                    TaskKey = "boiler-modbus",
                    Protocol = CollectionProtocolType.Modbus,
                    Connection = new CollectionConnectionDto
                    {
                        ConnectionKey = "main-plc",
                        ConnectionName = "Main PLC",
                        Protocol = CollectionProtocolType.Modbus,
                        Transport = "tcp",
                        Host = "127.0.0.1",
                        Port = 1502
                    },
                    Devices =
                    [
                        new CollectionDeviceDto
                        {
                            DeviceKey = "boiler-01",
                            DeviceName = "Boiler 01",
                            Points =
                            [
                                new CollectionPointDto
                                {
                                    PointKey = "supply-temperature",
                                    PointName = "Supply temperature",
                                    SourceType = "holding-register",
                                    Address = "40001",
                                    RawValueType = "Int16",
                                    Length = 1,
                                    Polling = new PollingPolicyDto { ReadPeriodMs = 1000 },
                                    Transforms =
                                    [
                                        new ValueTransformDto
                                        {
                                            TransformType = CollectionTransformType.Scale,
                                            Order = 0,
                                            Parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object>
                                            {
                                                ["factor"] = 0.1
                                            })
                                        }
                                    ],
                                    Mapping = new PlatformMappingDto
                                    {
                                        TargetType = CollectionTargetType.Telemetry,
                                        TargetName = "supplyTemperature",
                                        ValueType = CollectionValueType.Double
                                    }
                                }
                            ]
                        }
                    ]
                }
            ]
        });
        var savedConfig = await ReadApiResultAsync<EdgeCollectionConfigurationDto>(saveConfig);
        // 根据当前测试条件选择对应的验证路径。
        if (Fixture.Profile?.DataBase == DataBaseType.SonnetDB)
        {
            // 上游事务租约合同验收前，SonnetDB 可以注册 EdgeNode，配置写入必须拒绝。见 #1269。
            Assert.Equal((int)ApiCode.InValidData, savedConfig.Code);
            Assert.Contains("require verified transactional atomic updates", savedConfig.Msg);
            Assert.Null(savedConfig.Data);

            var rejectedVersions = await GetApiResultAsync<PagedData<CollectionConfigurationVersionDto>>(client, $"/api/Edge/{deviceId}/CollectionConfigVersions?limit=10");
            Assert.Equal((int)ApiCode.Success, rejectedVersions!.Code);
            Assert.Empty(rejectedVersions.Data!.rows);

            var rejectedAssignments = await GetApiResultAsync<PagedData<EdgeCollectionAssignmentDto>>(client, $"/api/Edge/{deviceId}/CollectionAssignments?limit=10");
            Assert.Equal((int)ApiCode.Success, rejectedAssignments!.Code);
            Assert.Empty(rejectedAssignments.Data!.rows);
            return;
        }

        Assert.Equal((int)ApiCode.Success, savedConfig.Code);
        Assert.NotNull(savedConfig.Data);
        Assert.Equal("ProductCollectionTemplate", savedConfig.Data!.SourceType);
        Assert.Equal(templateId.ToString("D"), savedConfig.Data.SourceId);

        var pulled = await GetApiResultAsync<EdgeCollectionConfigurationDto>(client, $"/api/Edge/{deviceId}/CollectionConfig");
        Assert.NotNull(pulled);
        Assert.Equal((int)ApiCode.Success, pulled!.Code);
        Assert.NotNull(pulled.Data);
        Assert.Equal(deviceId, pulled.Data!.EdgeNodeId);
        Assert.Equal("ProductCollectionTemplate", pulled.Data.SourceType);
        Assert.Equal(templateId.ToString("D"), pulled.Data.SourceId);
        Assert.Equal("7", pulled.Data.SourceVersion);

        var versions = await GetApiResultAsync<PagedData<CollectionConfigurationVersionDto>>(client, $"/api/Edge/{deviceId}/CollectionConfigVersions?limit=10");
        Assert.NotNull(versions);
        Assert.Equal((int)ApiCode.Success, versions!.Code);
        var versionRow = Assert.Single(versions.Data!.rows);
        Assert.Equal(savedConfig.Data.Version, versionRow.Version);
        Assert.Equal("ProductCollectionTemplate", versionRow.SourceType);
        Assert.Equal(templateId.ToString("D"), versionRow.SourceId);
        Assert.Equal(1, versionRow.TaskCount);
        Assert.False(string.IsNullOrWhiteSpace(versionRow.ConfigurationHash));

        var versionDetail = await GetApiResultAsync<CollectionConfigurationVersionDto>(client, $"/api/Edge/{deviceId}/CollectionConfigVersions/{versionRow.Version}");
        Assert.NotNull(versionDetail);
        Assert.Equal((int)ApiCode.Success, versionDetail!.Code);
        Assert.NotNull(versionDetail.Data!.Configuration);
        Assert.Equal(deviceId, versionDetail.Data.Configuration!.EdgeNodeId);
        Assert.Equal("ProductCollectionTemplate", versionDetail.Data.Configuration.SourceType);
        Assert.Equal(templateId.ToString("D"), versionDetail.Data.Configuration.SourceId);

        var assignments = await GetApiResultAsync<PagedData<EdgeCollectionAssignmentDto>>(client, $"/api/Edge/{deviceId}/CollectionAssignments?limit=10");
        Assert.NotNull(assignments);
        Assert.Equal((int)ApiCode.Success, assignments!.Code);
        var activeAssignment = Assert.Single(assignments.Data!.rows, item => item.Status == EdgeCollectionAssignmentStatus.Active);
        Assert.Equal(versionRow.Id, activeAssignment.CollectionConfigurationVersionId);
        Assert.Equal(versionRow.ConfigurationHash, activeAssignment.ConfigurationHash);
        Assert.Equal("ProductCollectionTemplate", activeAssignment.SourceType);
        Assert.Equal(templateId.ToString("D"), activeAssignment.SourceId);

        var runtimePull = await GetApiResultAsync<EdgeCollectionConfigurationPullResultDto>(
            runtime, $"/api/Edge/{token}/CollectionConfig/Pull");
        Assert.Equal((int)ApiCode.Success, runtimePull.Code);
        Assert.Equal(deviceId, runtimePull.Data!.GatewayId);
        Assert.Equal(deviceId, runtimePull.Data.EdgeNodeId);
        Assert.Equal(versionRow.Id, runtimePull.Data.ConfigurationVersionId);
        Assert.Equal(versionRow.Version, runtimePull.Data.ConfigurationVersion);
        Assert.Equal(versionRow.ConfigurationHash, runtimePull.Data.ConfigurationHash);
        Assert.Equal(activeAssignment.Id, runtimePull.Data.Assignment!.Id);
        Assert.Equal("boiler-modbus", Assert.Single(runtimePull.Data.Configuration.Tasks).TaskKey);

        var status = await GetApiResultAsync<EdgeCollectionVersionStatusDto>(client, $"/api/Edge/{deviceId}/CollectionVersionStatus");
        Assert.Equal((int)ApiCode.Success, status.Code);
        Assert.Equal(activeAssignment.Id, status.Data!.AssignmentId);
        Assert.Equal(versionRow.Id, status.Data.TargetConfigurationVersionId);
        Assert.Equal(versionRow.Version, status.Data.TargetConfigurationVersion);
        Assert.Equal(versionRow.ConfigurationHash, status.Data.TargetConfigurationHash);
        Assert.Equal(runtimePull.Data.PulledAt, status.Data.LastPulledAt);
        Assert.Null(status.Data.CurrentConfigurationVersion);
        Assert.Empty(status.Data.CurrentConfigurationHash);
        Assert.True(status.Data.HasDifference);
        Assert.False(status.Data.IsTargetApplied);
    }

    /// <summary>验证 EdgeTask_CanDispatchPullAcceptAndRejectInvalidTransition 对应的测试场景。</summary>
    [Fact]
    public async Task EdgeTask_CanDispatchPullAcceptAndRejectInvalidTransition()
    {
        using var client = Fixture.CreateClient();
        var created = await Fixture.CreateDeviceAsync(client, $"edge-task-{Guid.NewGuid():N}", DeviceType.Gateway);
        var deviceId = created.Data!.Id;
        var token = await Fixture.GetDeviceAccessTokenAsync(client, deviceId);
        var taskId = Guid.NewGuid();

        await Fixture.AuthorizeClientAsync(client);
        var dispatch = await client.PostAsJsonAsync("/api/EdgeTask/Dispatch", new EdgeTaskRequestDto
        {
            ContractVersion = "edge-task-v1",
            TaskId = taskId,
            TaskType = EdgeTaskType.HealthProbe,
            CreatedAt = DateTime.UtcNow,
            Address = new EdgeTaskAddressDto
            {
                TargetType = EdgeTaskTargetType.EdgeNode,
                DeviceId = deviceId,
                RuntimeType = "gateway",
                TargetKey = deviceId.ToString()
            },
            Parameters = new Dictionary<string, object> { ["probe"] = "ping" },
            Metadata = new Dictionary<string, string> { ["source"] = "test" }
        });
        var dispatchResult = await ReadApiResultAsync<EdgeTaskRequestDto>(dispatch);
        Assert.Equal((int)ApiCode.Success, dispatchResult.Code);

        using (var scope = Fixture.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var storedTask = await dbContext.EdgeTasks.AsNoTracking().SingleAsync(task => task.Id == taskId);
            Assert.Equal(deviceId, storedTask.GatewayId);
            Assert.Equal(EdgeTaskStatus.Pending, storedTask.Status);
            Assert.Equal(EdgeTaskType.HealthProbe, storedTask.TaskType);
        }

        var pulled = await GetApiResultAsync<List<EdgeTaskRequestDto>>(client, $"/api/EdgeTask/Dispatch/{token}");
        Assert.Equal((int)ApiCode.Success, pulled.Code);
        Assert.Contains(pulled.Data!, task => task.TaskId == taskId);

        using (var scope = Fixture.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var storedTask = await dbContext.EdgeTasks.AsNoTracking().SingleAsync(task => task.Id == taskId);
            Assert.Equal(EdgeTaskStatus.Sent, storedTask.Status);
            Assert.NotNull(storedTask.SentAt);
        }

        var accepted = await client.PostAsJsonAsync($"/api/EdgeTask/Dispatch/{token}/Accept", new EdgeTaskReceiptDto
        {
            ContractVersion = "edge-task-v1",
            TaskId = taskId,
            TargetType = EdgeTaskTargetType.EdgeNode,
            TargetKey = deviceId.ToString(),
            RuntimeType = "gateway",
            Status = EdgeTaskStatus.Accepted,
            ReportedAt = DateTime.UtcNow
        });
        var acceptedResult = await ReadApiResultAsync<object>(accepted);
        Assert.Equal((int)ApiCode.Success, acceptedResult.Code);

        var running = await client.PostAsJsonAsync("/api/EdgeTask/Receipt", new EdgeTaskReceiptDto
        {
            ContractVersion = "edge-task-v1",
            TaskId = taskId,
            TargetType = EdgeTaskTargetType.EdgeNode,
            TargetKey = deviceId.ToString(),
            RuntimeType = "gateway",
            Status = EdgeTaskStatus.Running,
            Progress = 25,
            ReportedAt = DateTime.UtcNow
        });
        var runningResult = await ReadApiResultAsync<EdgeTaskReceiptDto>(running);
        Assert.Equal((int)ApiCode.Success, runningResult.Code);

        using (var scope = Fixture.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var storedTask = await dbContext.EdgeTasks.AsNoTracking().SingleAsync(task => task.Id == taskId);
            Assert.Equal(EdgeTaskStatus.Running, storedTask.Status);
            Assert.Equal(25, storedTask.Progress);
            Assert.NotNull(storedTask.AcceptedAt);
            Assert.NotNull(storedTask.StartedAt);
            Assert.NotNull(storedTask.LastReceiptAt);
        }

        var invalid = await client.PostAsJsonAsync("/api/EdgeTask/Receipt", new EdgeTaskReceiptDto
        {
            ContractVersion = "edge-task-v1",
            TaskId = taskId,
            TargetType = EdgeTaskTargetType.EdgeNode,
            TargetKey = deviceId.ToString(),
            RuntimeType = "gateway",
            Status = EdgeTaskStatus.Accepted,
            ReportedAt = DateTime.UtcNow
        });
        var invalidResult = await ReadApiResultAsync<EdgeTaskReceiptDto>(invalid);
        Assert.Equal((int)ApiCode.InValidData, invalidResult.Code);
        Assert.Contains("Invalid edge task transition", invalidResult.Msg);

        var latest = await GetApiResultAsync<EdgeTaskReceiptDto>(client, $"/api/EdgeTask/Receipt/{deviceId}");
        Assert.Equal((int)ApiCode.Success, latest.Code);
        Assert.NotNull(latest.Data);
        Assert.Equal(EdgeTaskStatus.Running, latest.Data!.Status);
    }

    /// <summary>封装 WaitForTelemetryLatestAsync 使用的测试辅助逻辑。</summary>
    private static async Task<List<TelemetryDataDto>> WaitForTelemetryLatestAsync(HttpClient client, Guid deviceId, string keys)
    {
        ApiResult<List<TelemetryDataDto>>? result = null;

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        for (var attempt = 0; attempt < 30; attempt++)
        {
            result = await GetApiResultAsync<List<TelemetryDataDto>>(client, $"/api/Devices/{deviceId}/TelemetryLatest/{keys}");
            // 根据当前测试条件选择对应的验证路径。
            if (result?.Data?.Any() == true)
            {
                return result.Data;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        Assert.NotNull(result);
        Assert.Equal((int)ApiCode.Success, result!.Code);
        Assert.NotNull(result.Data);
        return result.Data!;
    }

    /// <summary>封装 GetApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> GetApiResultAsync<T>(HttpClient client, string requestUri)
    {
        var response = await client.GetAsync(requestUri);
        return await ReadApiResultAsync<T>(response);
    }

    /// <summary>封装 ReadApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response)
    {
        // 执行端请求路径可能携带凭据，失败时只输出 HTTP 方法和状态码。
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} returned HTTP {(int)response.StatusCode}.");

        var result = await response.Content.ReadFromJsonAsync<ApiResult<T>>();
        Assert.NotNull(result);
        return result!;
    }

    /// <summary>封装 ToDouble 使用的测试辅助逻辑。</summary>
    private static double ToDouble(object? value)
    {
        // 根据当前测试条件选择对应的验证路径。
        if (value is JsonElement element)
        {
            return element.ValueKind == JsonValueKind.String
                ? double.Parse(element.GetString()!)
                : element.GetDouble();
        }

        return Convert.ToDouble(value);
    }

}
