#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using IoTSharp.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace IoTSharp.Test;

/// <summary>使用配置选择中间件组合的通用集成测试宿主。</summary>
public sealed class AppFixture : AppInstance
{
    public const string ProfileEnvironmentVariable = "IOTSHARP_TEST_PROFILE";
    public string SelectedProfileName { get; private set; } = string.Empty;

    protected override async Task InitializeAppAsync()
    {
        SelectedProfileName = Environment.GetEnvironmentVariable(ProfileEnvironmentVariable)?.Trim()
            ?? AppFixtureProfileCatalog.DefaultProfileName;
        var profile = AppFixtureProfileCatalog.Get(SelectedProfileName);
        await profile.InitializeAsync(this);
    }

    internal async Task InitializeProfileAsync(IoTSharpTestProfile profile,
        Action<IServiceCollection>? configureTestServices = null)
        => await InitializeApplicationAsync(profile, configureTestServices);

    internal async Task StartContainerAsync(IContainer container)
    {
        _containers.Add(container);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        startup.CancelAfter(TimeSpan.FromMinutes(5));
        await container.StartAsync(startup.Token);
    }

    internal string CreateDataDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "IoTSharp.Test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _dataDirectories.Add(directory);
        return directory;
    }

    protected override async Task DisposeTestResourcesAsync()
    {
        ExceptionDispatchInfo? disposalFailure = null;
        for (var index = _containers.Count - 1; index >= 0; index--)
        {
            try { await _containers[index].DisposeAsync(); }
            catch (Exception exception) { disposalFailure ??= ExceptionDispatchInfo.Capture(exception); }
        }

        foreach (var directory in _dataDirectories)
        {
            if (!Directory.Exists(directory)) continue;
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        disposalFailure?.Throw();
    }

    private readonly List<IAsyncDisposable> _containers = [];
    private readonly List<string> _dataDirectories = [];
}
