#nullable enable

using IoTSharp.Contracts;
using IoTSharp.FlowRuleEngine;
using IoTSharp.TaskActions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Runtime;

public sealed class TaskExecutorScopeTests
{
    [Fact]
    public async Task ParallelCalls_IsolateActionsAndDisposeScopesOnFailure()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var calls = new Calls();
        await using var services = new ServiceCollection().AddSingleton(calls)
            .AddScoped<ScopedState>().AddScoped<ProbeAction>().BuildServiceProvider(validateScopes: true);
        await using var helper = new TaskExecutorHelper(NullLogger<TaskExecutorHelper>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AppSettings()));
        var first = helper.ExecuteScopedAsync(typeof(ProbeAction), new TaskActionInput { DeviceId = Guid.NewGuid() });
        var second = helper.ExecuteScopedAsync(typeof(ProbeAction), new TaskActionInput { DeviceId = Guid.Empty });
        try
        {
            Assert.Equal(2, calls.Actions.Distinct().Count());
            Assert.Equal(2, calls.States.Distinct().Count());
            Assert.All(calls.States, state => Assert.False(state.Disposed));
        }
        finally
        {
            calls.Release.TrySetResult();
        }
        await first.WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(timeout.Token));
        Assert.All(calls.States, state => Assert.True(state.Disposed));
        Assert.All(calls.Actions, instance => Assert.True(instance.Disposed));

        var directory = helper.GetTaskExecutorList();
        Assert.Contains(typeof(CustomeAlarmPullExcutor), directory.Values);
        directory.Clear();
        Assert.Equal(typeof(CustomeAlarmPullExcutor), helper.FindActionType(typeof(CustomeAlarmPullExcutor).FullName!));
        Assert.NotEmpty(helper.GetTaskExecutorList());
    }

    [Fact]
    public async Task LegacyFactory_ReturnsConcreteActionAndUsesConfiguredFactory()
    {
        var calls = new Calls();
        await using var services = new ServiceCollection().AddScoped<ScopedState>()
            .AddTransient(provider => new ProbeAction(provider.GetRequiredService<ScopedState>(), calls))
            .BuildServiceProvider(validateScopes: true);
        var helper = new TaskExecutorHelper(NullLogger<TaskExecutorHelper>.Instance,
            services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new AppSettings()));
        ProbeAction action;
        ScopedState state;
        await using (helper)
        {
            action = Assert.IsType<ProbeAction>(helper.CreateInstance(typeof(ProbeAction)));
            state = action.ServiceProvider.GetRequiredService<ScopedState>();
            Assert.False(action.Disposed);
            Assert.False(state.Disposed);
            var pair = helper.GetTaskExecutorList().First(entry => entry.Value == typeof(RangerCheckExcutor));
            Assert.IsType<RangerCheckExcutor>(helper.CreateInstance(pair.Key));
            Assert.IsType<RangerCheckExcutor>(helper.CreateInstanceByTypeName(pair.Value.FullName!));
        }
        Assert.True(state.Disposed);
        Assert.True(action.Disposed);
    }

    public sealed class Calls
    {
        public ConcurrentBag<ScopedState> States { get; } = new();
        public ConcurrentBag<ProbeAction> Actions { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ScopedState : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public sealed class ProbeAction(ScopedState state, Calls calls) : TaskAction, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
        public override async Task<TaskActionOutput> ExecuteAsync(TaskActionInput input)
        {
            Assert.Same(state, ServiceProvider.GetRequiredService<ScopedState>());
            calls.Actions.Add(this);
            calls.States.Add(state);
            await calls.Release.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (input.DeviceId == Guid.Empty)
                throw new InvalidOperationException();
            return new TaskActionOutput { ExecutionStatus = true };
        }
    }
}
