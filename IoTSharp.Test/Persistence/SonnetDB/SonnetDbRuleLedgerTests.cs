#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IoTSharp.Test.Persistence.SonnetDB;

public sealed class SonnetDbRuleLedgerTests : IDisposable
{
    private const string Message = "sonnetmq:telemetry:42";
    private const string Fingerprint = "original-content";
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _device = Guid.NewGuid();
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("iotsharp-rule-");
    private string PathToJournal => Path.Combine(_directory.FullName, "journal.db");
    private int _calls;

    private Task Run()
    {
        Interlocked.Increment(ref _calls);
        return Task.CompletedTask;
    }

    private Task ExecuteAsync(Func<Task> run, CancellationToken token = default)
        => new SonnetDbRuleLedger(PathToJournal).ExecuteOnceAsync(_tenant, _device, Message, Fingerprint, run, token);

    [Fact]
    public async Task Reopen_SkipsCompletedButRejectsContentMismatch()
    {
        await ExecuteAsync(Run);
        await ExecuteAsync(Run);
        var reopened = new SonnetDbRuleLedger(PathToJournal);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reopened.ExecuteOnceAsync(_tenant, _device, Message, "changed", Run, default));
        await ExecuteAsync(Run);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task Identity_SeparatesTenantsDevicesAndCaseSensitiveMessageIds()
    {
        var ledger = new SonnetDbRuleLedger(PathToJournal);
        await ledger.ExecuteOnceAsync(_tenant, _device, Message, Fingerprint, Run, default);
        await ledger.ExecuteOnceAsync(Guid.NewGuid(), _device, Message, Fingerprint, Run, default);
        await ledger.ExecuteOnceAsync(_tenant, Guid.NewGuid(), Message, Fingerprint, Run, default);
        await ledger.ExecuteOnceAsync(_tenant, _device, Message.ToUpperInvariant(), Fingerprint, Run, default);
        Assert.Equal(4, _calls);
    }

    [Fact]
    public async Task InFlight_RejectsConcurrentOwnerAndAllowsOtherMessages()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var owner = ExecuteAsync(async () =>
        {
            await Run();
            started.SetResult();
            await release.Task.WaitAsync(timeout.Token);
        }, timeout.Token);
        try
        {
            await started.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(Run, timeout.Token));
            await new SonnetDbRuleLedger(PathToJournal)
                .ExecuteOnceAsync(_tenant, _device, "other", Fingerprint, Run, timeout.Token);
        }
        finally
        {
            release.TrySetResult();
            await owner.WaitAsync(timeout.Token);
        }
        await ExecuteAsync(Run);
        Assert.Equal(2, _calls);
    }

    [Fact]
    public async Task Reopen_RuleFailureDoesNotRepeatEarlierSideEffects()
    {
        await Assert.ThrowsAsync<IOException>(() => ExecuteAsync(async () =>
        {
            await Run();
            throw new IOException("模拟外部服务响应丢失");
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(Run));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task FailedClaim_PreventsRuleFromStarting()
    {
        var ledger = new SonnetDbRuleLedger(PathToJournal);
        using (var connection = SonnetDbJournalConnection.Open(PathToJournal))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_claim BEFORE INSERT ON RuleExecution
                BEGIN SELECT RAISE(ABORT,'claim unavailable'); END;
                """;
            command.ExecuteNonQuery();
        }

        await Assert.ThrowsAsync<SqliteException>(() =>
            ledger.ExecuteOnceAsync(_tenant, _device, Message, Fingerprint, Run, default));
        Assert.Equal(0, _calls);
    }

    [Fact]
    public async Task Reopen_CompletionWriteFailureLeavesStartedMarker()
    {
        var ledger = new SonnetDbRuleLedger(PathToJournal);
        using (var connection = SonnetDbJournalConnection.Open(PathToJournal))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER fail_completion BEFORE UPDATE ON RuleExecution
                BEGIN SELECT RAISE(ABORT,'completion unavailable'); END;
                """;
            command.ExecuteNonQuery();
        }

        await Assert.ThrowsAsync<SqliteException>(() =>
            ledger.ExecuteOnceAsync(_tenant, _device, Message, Fingerprint, Run, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(Run));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task Cancellation_BeforeClaimDoesNotConsumeIdentity()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(Run, new CancellationToken(true)));
        Assert.Equal(0, _calls);
        await ExecuteAsync(Run);
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task Cancellation_WhileRunningBlocksReplay()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExecuteAsync(async () =>
        {
            await Run();
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        }, cancel.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(Run));
        Assert.Equal(1, _calls);
    }

    [Fact]
    public async Task Cancellation_AfterSuccessfulSideEffectStillRecordsCompletion()
    {
        using var cancel = new CancellationTokenSource();
        await ExecuteAsync(() =>
        {
            cancel.Cancel();
            return Run();
        }, cancel.Token);
        await ExecuteAsync(Run);
        Assert.Equal(1, _calls);
    }

    /// <summary>只清理本用例独占目录中的 SQLite 文件和旁路日志。</summary>
    public void Dispose()
    {
        File.Delete(PathToJournal);
        File.Delete(PathToJournal + "-wal");
        File.Delete(PathToJournal + "-shm");
        File.Delete(PathToJournal + "-journal");
        _directory.Delete();
    }
}
