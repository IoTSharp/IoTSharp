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

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    protected override async Task InitializeAppAsync()
    {
        SelectedProfileName = Environment.GetEnvironmentVariable(ProfileEnvironmentVariable)?.Trim()
            ?? AppFixtureProfileCatalog.DefaultProfileName;
        var profile = AppFixtureProfileCatalog.Get(SelectedProfileName);
        await profile.InitializeAsync(this);
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    internal async Task InitializeProfileAsync(IoTSharpTestProfile profile,
        Action<IServiceCollection>? configureTestServices = null)
        => await InitializeApplicationAsync(profile, configureTestServices);

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    internal async Task StartContainerAsync(IContainer container)
    {
        _containers.Add(container);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestCancellationToken);
        startup.CancelAfter(TimeSpan.FromMinutes(5));
        await container.StartAsync(startup.Token);
    }

    /// <summary>封装 CreateDataDirectory 使用的测试辅助逻辑。</summary>
    internal string CreateDataDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "IoTSharp.Test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        _dataDirectories.Add(directory);
        return directory;
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    protected override async Task DisposeTestResourcesAsync()
    {
        ExceptionDispatchInfo? disposalFailure = null;
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        for (var index = _containers.Count - 1; index >= 0; index--)
        {
            try { await _containers[index].DisposeAsync(); }
            // 捕获预期异常，继续完成当前测试的清理和断言。
            catch (Exception exception) { disposalFailure ??= ExceptionDispatchInfo.Capture(exception); }
        }

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var directory in _dataDirectories)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (!Directory.Exists(directory)) continue;
            try { Directory.Delete(directory, recursive: true); }
            // 捕获预期异常，继续完成当前测试的清理和断言。
            catch (IOException) { }
            // 捕获预期异常，继续完成当前测试的清理和断言。
            catch (UnauthorizedAccessException) { }
        }

        disposalFailure?.Throw();
    }

    private readonly List<IAsyncDisposable> _containers = [];
    private readonly List<string> _dataDirectories = [];
}
