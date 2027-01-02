#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.EventBus;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace IoTSharp.Test.Devices;

/// <summary>为设备 HTTP 与 MQTT 上报测试提供独立数据上下文和可控入队回执。</summary>
internal sealed class ControlledPublisher : IPublisher
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Confirmation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool FailActivity { get; init; }
    public List<(DataCatalog Route, PlayloadData Message)> Reports { get; } = new();
    public List<(Guid DeviceId, ActivityStatus Activity)> Activities { get; } = new();

    /// <summary>使用每个测试独有的内存库，避免跨请求共享设备。</summary>
    internal static void AddDeviceDatabase(IServiceCollection services)
    {
        var database = Guid.NewGuid().ToString("N");
        services.AddEntityFrameworkInMemoryDatabase();
        services.AddSingleton<IDataBaseModelBuilderOptions, TestModelBuilderOptions>();
        services.AddDbContext<ApplicationDbContext>((provider, options) =>
            options.UseInMemoryDatabase(database).UseInternalServiceProvider(provider));
    }

    public Task PublishTelemetryData(PlayloadData msg) => Record(DataCatalog.TelemetryData, msg);
    public Task PublishAttributeData(PlayloadData msg) => Record(DataCatalog.AttributeData, msg);

    private Task Record(DataCatalog route, PlayloadData msg)
    {
        Reports.Add((route, msg));
        Started.TrySetResult();
        return Confirmation.Task;
    }

    public Task PublishActive(Guid devid, ActivityStatus activity)
    {
        Activities.Add((devid, activity));
        return FailActivity ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
    }

    public Task<EventBusMetrics> GetMetrics() => throw new NotSupportedException();
    public Task PublishCreateDevice(Guid devid) => throw new NotSupportedException();
    public Task PublishDeleteDevice(Guid devid) => throw new NotSupportedException();
    public Task PublishConnect(Guid devid, ConnectStatus devicestatus) => throw new NotSupportedException();
    public List<CreateAlarmDto> Alarms { get; } = new();
    public Task PublishDeviceAlarm(CreateAlarmDto alarmDto)
    {
        Alarms.Add(alarmDto);
        Started.TrySetResult();
        return Confirmation.Task;
    }

    private sealed class TestModelBuilderOptions : IDataBaseModelBuilderOptions
    {
        public IInfrastructure<IServiceProvider> Infrastructure { get; set; } = null!;
        public void OnModelCreating(ModelBuilder modelBuilder) { }
    }
}
