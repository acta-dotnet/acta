using System.Data.Common;
using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Jobs;

/// <summary>
/// On SQL Server a reset takes the named lock of each signal and child latch the job holds before it locks its row
/// (docs/sql-internals.md, "Step, checkpoint and rate locks"). One first stored after it read those names is held
/// against it by the repeated completion of an older attempt, or by a transaction, staged here by hand,
/// that holds its row exclusively and then asks for the job's row.
/// </summary>
[Deploys("add-numbers")]
public sealed class SqlServerClearLateSignalTests : ActaRuntimeTestBase<SqlServerConformanceFixture, JobsOf<SqlServerClearLateSignalTests>>
{
    // The theories hold a job's or a checkpoint's row until another session waits on it, which would stall any spec that
    // scans those tables.
    protected override bool OwnSchema => true;

    private SignalsOperations Signals => Services.GetRequiredService<SignalsOperations>();

    /// <summary>The statement the reset sends, which tells its sessions apart from any other's on the server.</summary>
    private string ClearBatch => $"DELETE FROM {Db.Schema}.checkpoints WITH (UPDLOCK, ROWLOCK, READPAST)";

    [Theory(
        DisplayName = "A signal or child latch first stored while a clear waits is cleared, also while an older attempt's repeated completion holds it"
    )]
    [InlineData(CheckpointKind.Signal, false)]
    [InlineData(CheckpointKind.Signal, true)]
    [InlineData(CheckpointKind.Child, false)]
    public async Task Clear_clears_a_late_checkpoint_a_repeated_completion_holds(CheckpointKind late, bool besideAFreeOne)
    {
        var ct = TestContext.Current.CancellationToken;
        // One restart of the clear is the engine's answer here, not a deadlock, so only the clear runs with a second
        // attempt: the census still fails the run on any deadlock.
        await using var twoAttempts = BuildProvider<JobsOf<SqlServerClearLateSignalTests>>("two-attempts", services =>
            services.Configure<SqlProviderOptions>(o => o.Advanced.DeadlockRetryAttempts = 2)
        );
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();

        // A batch takes its jobs_state rows in job id order: the held job is the higher id, so the batch stops after it has
        // passed the clearing job's row, holding that job's signal.
        long[] ids = [await EnqueueAsync(ct), await EnqueueAsync(ct)];
        var held = Assert.Single(await execution.ClaimJobAsync(ns, workerId, ClaimedAttempt.LeaseTtlSeconds, ids.Max(), ct));
        var first = Assert.Single(await execution.ClaimJobAsync(ns, workerId, ClaimedAttempt.LeaseTtlSeconds, ids.Min(), ct));
        var second = await ExecutionFenceStaging.ExecutingAsync(Db, first.JobId, ct, first.ExecutionNumber + 1, workerId);

        // The clear has read the names, "gate" alone, once it waits for that signal's lock.
        await RaiseAsync(second.JobId, "gate", ct);
        await using var gateHolder = await Db.OpenConnectionAsync(ct);
        await using var gate = await gateHolder.BeginTransactionAsync(ct);
        await TakeSignalLockAsync(gate, second.JobId, "gate", ct);
        var clear = ClearAsync(twoAttempts, second, ct);
        await LockWaitProbe.WaitAsync(Db, ClearBatch, LockWait.ApplicationLock, clear, gate, ct);

        // Alone, the awaited checkpoint is found only by a read that sees a row the completion holds; "other" is held by no
        // one. A wait on a child awaits the latch named for the child's ref.
        var awaited = late == CheckpointKind.Child ? RaiseChildLatch.Name(held.JobRef.Value) : "go";
        await RaiseAsync(second.JobId, awaited, ct, late);
        if (besideAFreeOne)
        {
            await RaiseAsync(second.JobId, "other", ct);
        }

        // Attempt 1's completion, which awaited that checkpoint, is sent again in one batch with a job whose row another
        // transaction holds.
        await using var rowHolder = await Db.OpenConnectionAsync(ct);
        await using var row = await rowHolder.BeginTransactionAsync(ct);
        await JobRowLock.TakeAsync(Db, row, "jobs_state", held.JobId, noWait: false, ct);
        var suspension = CompletionTestOps.Landing(first) with
        {
            EventCode = EventCode.JobExecutionYielded,
            RescheduleEventCode = EventCode.JobSuspended,
            WaitSignalName = awaited,
        };
        var batch = execution.CompleteExecutionsAsync(
            new CompleteExecutionsCommand(workerId, [suspension, CompletionTestOps.Landing(held)]),
            ct
        );
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, batch, row, ct);

        await gate.RollbackAsync(ct);
        // The clear waits for the batch, which holds the awaited checkpoint's lock. One that does not know the name returns at
        // once, and the last assertion reports what it left.
        try
        {
            await LockWaitProbe.WaitAsync(Db, ClearBatch, LockWait.ApplicationLock, clear, row, ct);
        }
        catch (InvalidOperationException) when (clear.IsCompletedSuccessfully) { }
        Assert.False(batch.IsCompleted, "the batch finished while another transaction held one of its rows");
        await row.RollbackAsync(ct);

        var answers = (await batch.WaitAsync(SpecWaits.Gate, ct)).Rows.ToDictionary(r => r.JobId, r => r.Action);
        Assert.Equal(CompleteExecutionsAction.Completed, answers[held.JobId]);
        Assert.NotEqual(CompleteExecutionsAction.Completed, answers[second.JobId]);
        await clear.WaitAsync(SpecWaits.Gate, ct);
        Assert.Empty(await SignalNamesAsync(second.JobId, ct));
    }

    [Fact(DisplayName = "With one attempt a reset that finds a signal first stored while it waited throws 51205 and clears nothing")]
    public async Task Reset_with_one_attempt_throws_and_clears_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await ExecutionFenceStaging.ExecutingAsync(Db, await EnqueueAsync(ct), ct);
        await RaiseAsync(job.JobId, "gate", ct);
        await using var gateHolder = await Db.OpenConnectionAsync(ct);
        await using var gate = await gateHolder.BeginTransactionAsync(ct);
        await TakeSignalLockAsync(gate, job.JobId, "gate", ct);
        var clear = ClearAsync(Services, job, ct);
        await LockWaitProbe.WaitAsync(Db, ClearBatch, LockWait.ApplicationLock, clear, gate, ct);
        await RaiseAsync(job.JobId, "go", ct);
        await gate.RollbackAsync(ct);

        var refused = await Assert.ThrowsAsync<SqlException>(() => clear.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(51205, refused.Number);
        Assert.Equal(["gate", "go"], await SignalNamesAsync(job.JobId, ct));
    }

    [Theory(
        DisplayName = "A clear passes a signal's row that another transaction holds exclusively before it asks for the job's row, with no deadlock"
    )]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clear_passes_a_signal_row_held_exclusively(bool storedBefore)
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await ExecutionFenceStaging.ExecutingAsync(Db, await EnqueueAsync(ct), ct);
        await ClearAsync(Services, job, ct);
        await RaiseAsync(job.JobId, "gate", ct);
        await using var gateHolder = await Db.OpenConnectionAsync(ct);
        await using var gate = await gateHolder.BeginTransactionAsync(ct);
        await TakeSignalLockAsync(gate, job.JobId, "gate", ct);
        var clear = ClearAsync(Services, job, ct);
        await LockWaitProbe.WaitAsync(Db, ClearBatch, LockWait.ApplicationLock, clear, gate, ct);

        // A transaction staged by hand holds a signal's row exclusively and asks for the job's row after it. A raise and a
        // completion take the job's row before they store a signal or a latch, so the look must tolerate this order and no
        // engine writer produces it today. The row is a new one, or one stored since the clear read the names that the
        // transaction writes again: with read-committed snapshot on, a read that takes no locks still finds the second.
        if (storedBefore)
        {
            await RaiseAsync(job.JobId, "go", ct);
        }

        await using var writerHolder = await Db.OpenConnectionAsync(ct);
        await using var writer = await writerHolder.BeginTransactionAsync(ct);
        await TakeSignalLockAsync(writer, job.JobId, "go", ct);
        var signal = $"job_id = {job.JobId} AND checkpoint_kind_code = {(byte)CheckpointKind.Signal} AND checkpoint_name = 'go'";
        await ExecuteAsync(
            writer,
            storedBefore
                ? $"UPDATE {Db.Schema}.checkpoints SET version = version + 1 WHERE {signal}"
                : $"INSERT INTO {Db.Schema}.checkpoints (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id)"
                    + $" VALUES ({job.JobId}, {(byte)CheckpointKind.Signal}, 'go', {(byte)CheckpointStatus.Set}, 0)",
            ct
        );

        // The clear counts itself after its delete, so one that waits for the count's row holds the job's row with the
        // writer's signal behind it. One that waits for that signal instead is a deadlock once the writer asks for the job's
        // row.
        await using var countHolder = await Db.OpenConnectionAsync(ct);
        await using var count = await countHolder.BeginTransactionAsync(ct);
        await ExecuteAsync(
            count,
            $"IF NOT EXISTS (SELECT 1 FROM {Db.Schema}.checkpoints WITH (UPDLOCK, ROWLOCK) WHERE job_id = {job.JobId}"
                + $" AND checkpoint_kind_code = {(byte)CheckpointKind.Reset} AND checkpoint_name = 'sys.reset')"
                + " THROW 50000, 'The reset count is not stored.', 1;",
            ct
        );
        await gate.RollbackAsync(ct);
        await LockWaitProbe.WaitAsync(Db, ClearBatch, LockWait.Row, clear, count, ct);
        async Task TakeJobRowAsync() => await JobRowLock.TakeAsync(Db, writer, "jobs_state", job.JobId, noWait: false, ct);
        var writerTakesJob = TakeJobRowAsync();
        await LockWaitProbe.WaitAsync(Db, $"FROM {Db.Schema}.jobs_state WITH (UPDLOCK, ROWLOCK) WHERE", LockWait.Row, writerTakesJob, ct);
        await count.RollbackAsync(ct);

        await clear.WaitAsync(SpecWaits.Gate, ct);
        await writerTakesJob.WaitAsync(SpecWaits.Gate, ct);
        await writer.CommitAsync(ct);
        Assert.Equal(["go"], await SignalNamesAsync(job.JobId, ct));
    }

    private static Task ClearAsync(IServiceProvider host, ExecutionFence job, CancellationToken ct) =>
        host.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(job), ct);

    private async Task<long> EnqueueAsync(CancellationToken ct) =>
        (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct)).JobId;

    private async Task RaiseAsync(long jobId, string name, CancellationToken ct, CheckpointKind kind = CheckpointKind.Signal)
    {
        var raise = new RaiseJobSignalCheckpoint(jobId, kind, name, 0, null, new JobControlInput("op", null, null));
        Assert.Equal(ControlAction.Applied, (await Signals.RaiseJobSignalAsync(raise, ct)).Action);
    }

    private async Task<IEnumerable<string>> SignalNamesAsync(long jobId, CancellationToken ct) =>
        (await ReadSignalsAsync(jobId, ct)).Select(s => s.CheckpointName).Order(StringComparer.Ordinal);

    /// <summary>Takes the signal's named lock as a raise of it does, until <paramref name="transaction"/> ends.</summary>
    private Task TakeSignalLockAsync(DbTransaction transaction, long jobId, string name, CancellationToken ct) =>
        ExecuteAsync(
            transaction,
            "DECLARE @r INT; "
                + $"EXEC @r = sp_getapplock N'{Db.Schema}.checkpoint:{jobId}:{(byte)CheckpointKind.Signal}:{name}', 'Exclusive', 'Transaction', 0; "
                + "IF @r < 0 THROW 50000, 'The signal''s lock was not granted.', 1;",
            ct
        );

    private static async Task ExecuteAsync(DbTransaction transaction, string sql, CancellationToken ct)
    {
        await using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
