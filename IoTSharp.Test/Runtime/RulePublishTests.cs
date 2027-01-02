using System;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.TaskActions;
using IoTSharp.Test.Devices;
using Xunit;

namespace IoTSharp.Test.Runtime;

public sealed class RulePublishTests
{
    [Theory]
    [InlineData("alarm", false)]
    [InlineData("alarm", true)]
    [InlineData("telemetry", false)]
    [InlineData("telemetry", true)]
    [InlineData("attribute", false)]
    [InlineData("attribute", true)]
    public async Task Publishing_AwaitsConfirmationAndPropagatesFailure(string kind, bool success)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var publisher = new ControlledPublisher();
        TaskAction action = kind switch
        {
            "alarm" => new PublishAlarmDataTask(publisher),
            "telemetry" => new PublishTelemetryDataTask(publisher),
            _ => new PublishAttributeDataTask(publisher)
        };
        var work = action.ExecuteAsync(new TaskActionInput
        {
            DeviceId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CustomerId = Guid.NewGuid(),
            Input = """{"value":42}"""
        });
        await Task.WhenAny(work, publisher.Started.Task).WaitAsync(timeout.Token);
        Assert.False(work.IsCompleted);
        if (success)
            publisher.Confirmation.SetResult();
        else
            publisher.Confirmation.SetException(new TimeoutException("private error"));
        var result = await work.WaitAsync(timeout.Token);
        Assert.Equal(success, result.ExecutionStatus);
        Assert.DoesNotContain("private error", result.Output);
    }
}
