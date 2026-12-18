using System.Data.Common;
using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// A handler write that waits on the job's row while another transaction takes the job from its attempt reads the row
/// as that transaction committed it, and so does the attempt's completion. The other transaction is the recovery
/// pass's reclaim of the attempt's expired lease, held open, or an operator's cancel, stopped at the second of the
/// job's rows. SQLite runs one writer at a time, so no write waits there.
/// </summary>
[ConformanceSpec(
    "execution.fence-wait",
    "A write that waited on a reclaim or a cancel of its job changes nothing",
    Area = "Execution",
    Contract = "A handler write or a completion that waited on a reclaim or a cancel of its attempt's job is refused when that transaction commits, and changes nothing."
)]
[Deploys("add-numbers")]
public sealed class ExecutionFenceWaitSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ExecutionFenceWaitSpec>>
{
    // Each fact holds a reclaim's or a cancel's transaction open until a write waits on it: the job's rows, its worker's
    // row and the event it wrote, which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Theory(DisplayName = "A fenced write that waited on a reclaim or a cancel of its job is refused and writes nothing")]
    [InlineData("reclaim", "variable-set")]
    [InlineData("reclaim", "variable-delete")]
    [InlineData("reclaim", "step-start")]
    [InlineData("reclaim", "step-complete")]
    [InlineData("reclaim", "sleep")]
    [InlineData("reclaim", "signal-wait")]
    [InlineData("reclaim", "child-wait")]
    [InlineData("reclaim", "child-start")]
    [InlineData("reclaim", "note")]
    [InlineData("reclaim", "state-reset")]
    [InlineData("cancel", "variable-set")]
    [InlineData("cancel", "variable-delete")]
    [InlineData("cancel", "step-start")]
    [InlineData("cancel", "step-complete")]
    [InlineData("cancel", "sleep")]
    [InlineData("cancel", "signal-wait")]
    [InlineData("cancel", "child-wait")]
    [InlineData("cancel", "child-start")]
    [InlineData("cancel", "note")]
    [InlineData("cancel", "state-reset")]
    public async Task A_write_behind_the_taker_is_refused(string taker, string write)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no write waits on another.");
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        using var attempt = await ClaimAsync(job, ct);
        var (act, statement) = await PrepareAsync(attempt, write, ct);
        var before = await HandlerRows.RenderAsync(Services, job.JobId, withState: false, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        var (held, blocker, finish) = await TakeAsync(taker, connection, job, ct);
        await using var transaction = held;
        var writing = act();
        await LockWaitProbe.WaitAsync(Db, statement, LockWait.Row, writing, blocker, ct);
        await finish();

        await Assert.ThrowsAsync<ExecutionFencedException>(() => writing);
        Assert.True(attempt.Ctx.Fenced);
        Assert.Equal(before, WithoutLandedLatches(await HandlerRows.RenderAsync(Services, job.JobId, withState: false, ct)));
        Assert.Equal(StatusAfter(taker), (await ReadJobAsync(job.JobId, ct)).Status);
    }

    [Theory(DisplayName = "A completion that waited on a reclaim or a cancel of its job settles nothing")]
    [InlineData("reclaim")]
    [InlineData("cancel")]
    public async Task A_completion_behind_the_taker_settles_nothing(string taker)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no write waits on another.");
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        using var attempt = await ClaimAsync(job, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        var (held, blocker, finish) = await TakeAsync(taker, connection, job, ct);
        await using var transaction = held;
        var completing = Services
            .GetRequiredService<ExecutionOperations>()
            .CompleteAsync(attempt.WorkerId, CompletionTestOps.Landing(attempt.Claim), ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completing, blocker, ct);
        await finish();

        // The answer names what took the job, as that transaction committed it.
        var answer = await completing;
        Assert.Equal(taker == "reclaim" ? CompleteExecutionsAction.NotOwner : CompleteExecutionsAction.AlreadyTerminal, answer.Action);
        Assert.Equal((byte)StatusAfter(taker), answer.FinalJobStatusCode);
        var state = await ReadJobAsync(job.JobId, ct);
        Assert.Equal(StatusAfter(taker), state.Status);
        Assert.Equal(0, state.JobState.ResultFormatId);
    }

    private static JobStatus StatusAfter(string taker) => taker == "reclaim" ? JobStatus.Ready : JobStatus.Cancelled;

    // A cancel's walk cancels a child the attempt enqueued, and that child's landing sets its latch on the parent: the one
    // handler row a cancel adds. A wait that armed would have left the latch Pending, which stays in the comparison.
    private static string WithoutLandedLatches(string rows) =>
        string.Join(
            "\n",
            rows.Split('\n')
                .Where(row =>
                    !(row.StartsWith("checkpoint Child ", StringComparison.Ordinal) && row.Contains(" Set ", StringComparison.Ordinal))
                )
        );

    private async Task<EnqueueJobResponse> EnqueueAsync(CancellationToken ct) =>
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

    private async Task<Attempt> ClaimAsync(EnqueueJobResponse job, CancellationToken ct) =>
        await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            NamespaceId,
            "add-numbers",
            job,
            await ChaosSpecHelpers.WorkerIdAsync(Db, NamespaceId, ct),
            ct
        );

    // The transaction that takes the job from its attempt, stopped while it holds the job's state row: a reclaim before
    // its commit, or a cancel waiting for the job's jobs row, which it locks second. Finish lets it commit. A wait behind
    // the cancel names no blocker, since the lock it waits on is the cancel's session's.
    private async Task<(DbTransaction Held, DbTransaction? Blocker, Func<Task> Finish)> TakeAsync(
        string taker,
        DbConnection connection,
        EnqueueJobResponse job,
        CancellationToken ct
    )
    {
        if (taker == "reclaim")
        {
            await ChaosSpecHelpers.ExpireLeaseAsync(Db, job.JobId, ct);
            var reclaim = await BeginReclaimAsync(connection, ct);
            return (reclaim, reclaim, () => reclaim.CommitAsync(ct));
        }

        var gate = await RowLockGate.HoldAsync(Db, connection, "jobs", "job_id", job.JobId, ct);
        var cancel = Jobs.CancelAsync(job, ct: ct);
        await LockWaitProbe.WaitAsync(
            Db,
            Db.Provider == DbProvider.SqlServer ? "@p_job_id" : "cancel_job_lock",
            LockWait.Row,
            cancel,
            gate,
            ct
        );
        return (gate, null, async () =>
        {
            await gate.RollbackAsync(ct);
            Assert.Equal(ControlAction.Applied, (await cancel).Action);
        });
    }

    // What the attempt did while it held the job, and the write it makes once the other transaction holds the job's
    // row, with a fragment of the statement that write waits in.
    private async Task<(Func<Task> Act, string Statement)> PrepareAsync(Attempt attempt, string write, CancellationToken ct)
    {
        var ctx = attempt.Ctx;
        var sqlServer = Db.Provider == DbProvider.SqlServer;
        switch (write)
        {
            case "variable-set":
                return (() => ctx.SetVariableAsync("receipt", "stale"), "access_job_checkpoint");
            case "variable-delete":
                await ctx.SetVariableAsync("receipt", "kept");
                return (() => ctx.DeleteVariableAsync("receipt"), "access_job_checkpoint");
            case "step-start":
                // Only an at-most-once step has a start.
                return (() => ctx.RunStepAsync("charge", step => Task.FromResult(13), atMostOnce: true), "start_job_step");
            case "step-complete":
                // The step is started while the attempt holds the job, and its body ends once the row is held.
                var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var running = ctx.RunStepAsync("ship", async step =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(SpecWaits.Gate, ct);
                    return 13;
                });
                await entered.Task.WaitAsync(SpecWaits.Gate, ct);
                return (
                    () =>
                    {
                        release.TrySetResult();
                        return running;
                    },
                    "record_job_step"
                );
            case "sleep":
                return (() => ctx.SleepAsync("nap", TimeSpan.FromHours(1)), "arm_or_consume_job_sleep_timer");
            case "signal-wait":
                return (() => ctx.WaitSignalAsync("approval", TimeSpan.FromHours(1)), "wait_job_signal");
            case "child-wait":
                var child = await ctx.EnqueueChildAsync("child-a", TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 1)));
                return (() => ctx.WaitChildAsync(child), "wait_job_signal");
            case "child-start":
                return (
                    () => ctx.EnqueueChildAsync("child-b", TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(9, 9))),
                    "enqueue_job"
                );
            case "note":
                return (() => ctx.NoteAsync("stale note"), sqlServer ? "@p_worker_id" : "owner");
            case "state-reset":
                await ctx.SetVariableAsync("receipt", "kept");
                return (() => ctx.ResetStateAsync(), sqlServer ? "@p_execution_number" : "reset_job_state_lock");
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, null);
        }
    }

    // The recovery pass's reclaim, on the caller's open transaction, which then holds the job's row it moved.
    // On CockroachDB and YugabyteDB a transient 40001 on the setup call retries before the fenced write starts;
    // PostgreSQL and SQL Server never retry here so the deadlock census counts every conflict.
    private async Task<DbTransaction> BeginReclaimAsync(DbConnection connection, CancellationToken ct)
    {
        var retrySerialization = Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer != PgServer.PostgreSql;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            try
            {
                await ReclaimAsync(connection, transaction, ct);
                return transaction;
            }
            catch (DbException ex) when (retrySerialization && ex.SqlState == "40001" && waited.Elapsed < SpecWaits.Converge)
            {
                await transaction.DisposeAsync();
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
    }

    private async Task ReclaimAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            Db.Provider == DbProvider.SqlServer
                ? $"EXEC {Db.Qualify("reclaim_stuck_jobs")} @p_namespace_id = {NamespaceId}, @p_batch_size = {ReclaimStuckJobsCommand.BatchSize}, @p_after_worker_id = 0, @p_after_job_id = 0"
                : $"SELECT job_id FROM {Db.Qualify("reclaim_stuck_jobs")}({NamespaceId}, {ReclaimStuckJobsCommand.BatchSize}, 0, 0, "
                    + $"CAST({AdvisoryLockKey.Schedules(Db.Schema)} AS INT4))";
        Assert.NotNull(await cmd.ExecuteScalarAsync(ct));
    }
}
