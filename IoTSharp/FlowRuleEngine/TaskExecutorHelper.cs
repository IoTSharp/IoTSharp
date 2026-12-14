using IoTSharp.Contracts;
using IoTSharp.TaskActions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace IoTSharp.FlowRuleEngine
{
    public class TaskExecutorHelper : IDisposable, IAsyncDisposable
    {

        private readonly IServiceScopeFactory _scopes;
        private readonly Lazy<IServiceScope> _legacyScope;
        private readonly Lazy<ExecutorTypes> _types = new(LoadTypesInfo);

        public TaskExecutorHelper(ILogger<TaskExecutorHelper> logger, IServiceScopeFactory scopeFactor, IOptions<AppSettings> options)
        {
            _scopes = scopeFactor;
            _legacyScope = new Lazy<IServiceScope>(scopeFactor.CreateScope);
        }

        /// <summary>返回独立副本，避免调用方修改并发共享的类型目录。</summary>
        public Dictionary<string, Type> GetTaskExecutorList() => new(_types.Value.ByName);

        /// <summary>按显示名创建执行入口，未注册名称返回空。</summary>
        public TaskAction CreateInstance(string name)
            => _types.Value.ByName.TryGetValue(name, out var type) ? CreateInstance(type) : null;

        /// <summary>按完整类型名创建执行入口，未注册名称返回空。</summary>
        public TaskAction CreateInstanceByTypeName(string typename)
            => _types.Value.ByTypeName.TryGetValue(typename, out var type) ? CreateInstance(type) : null;

        /// <summary>兼容需要具体类型的旧调用方，仅在实际创建时分配随助手释放的作用域。</summary>
        public TaskAction CreateInstance(Type t)
            => ResolveAction(_legacyScope.Value.ServiceProvider, t, out _);

        /// <summary>解析动作类型，运行和调试路径仅保留类型，不在共享作用域提前实例化。</summary>
        internal Type FindActionType(string typeName) => _types.Value.ByTypeName.GetValueOrDefault(typeName);

        /// <summary>带依赖的执行器沿用容器工厂，旧式无参执行器继续由调用方创建。</summary>
        private static TaskAction ResolveAction(IServiceProvider provider, Type type, out bool owned)
        {
            owned = type.GetConstructors().FirstOrDefault()?.GetParameters().Any() != true;
            var action = (owned ? Activator.CreateInstance(type) : provider.GetRequiredService(type)) as TaskAction;
            if (action != null)
                action.ServiceProvider = provider;
            return action;
        }

        /// <summary>执行器及其依赖随本次动作独立创建和释放，包括异常退出。</summary>
        internal async Task<TaskActionOutput> ExecuteScopedAsync(Type type, TaskActionInput input)
        {
            await using var scope = _scopes.CreateAsyncScope();
            var action = ResolveAction(scope.ServiceProvider, type, out var owned);
            try
            {
                return await action.ExecuteAsync(input);
            }
            finally
            {
                // 容器注册的执行器由当前作用域释放，避免重复 Dispose。
                if (owned && action is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync();
                else if (owned && action is IDisposable disposable)
                    disposable.Dispose();
            }
        }

        public void Dispose()
        {
            if (_legacyScope.IsValueCreated)
                _legacyScope.Value.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            if (_legacyScope.IsValueCreated && _legacyScope.Value is IAsyncDisposable asyncScope)
                await asyncScope.DisposeAsync();
            else
                Dispose();
        }

        private sealed record ExecutorTypes(Dictionary<string, Type> ByName, Dictionary<string, Type> ByTypeName);

        /// <summary>一次构造完整索引，先保留主程序实现，再补充内置动作。</summary>
        private static ExecutorTypes LoadTypesInfo()
        {
            var names = new Dictionary<string, Type>();
            var typeNames = new Dictionary<string, Type>();
            foreach (var assembly in new[] { Assembly.GetEntryAssembly(), typeof(TaskExecutorHelper).Assembly, typeof(TaskAction).Assembly }.Distinct())
            {
                if (assembly == null)
                    continue;
                foreach (var type in assembly.GetTypes().Where(t => t.BaseType == typeof(TaskAction) && !t.IsAbstract))
                {
                    var name = type.GetCustomAttribute<DisplayNameAttribute>()?.DisplayName ?? type.FullName;
                    if (names.TryAdd(name, type))
                        typeNames.TryAdd(type.FullName, type);
                }
            }
            return new ExecutorTypes(names, typeNames);
        }
    }
}

