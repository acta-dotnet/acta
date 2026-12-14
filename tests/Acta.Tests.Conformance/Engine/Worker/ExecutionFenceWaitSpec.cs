using System.Data.Common;
using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// A handler write that waits on the job's row while another transaction takes the job from its attempt reads the row
/// as that transaction committed it. The other transaction here is the recovery pass's reclaim of the attempt's expired
/// lease, held open until the write waits on it. SQLite runs one writer at a time, so no write waits there.
/// </summary>
[ConformanceSpec(
    "execution.fence-wait",
    "A handler write that waited on its job's reclaim changes nothing",
    Area = "Execution",
    Contract = "A fenced handler write that waited on a transaction taking its attempt's job is refused when that transaction commits, and writes nothing."
)]
[Deploys("add-numbers")]
public sealed class ExecutionFenceWaitSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ExecutionFenceWaitSpec>>
{
    // Each fact holds a reclaim's transaction open until a write waits on it: the job's state row, its worker's row and
    // the event it wrote, which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Theory(DisplayName = "A fenced write that waited on a reclaim of its attempt is refused and writes nothing")]
    [InlineData("variable-set")]
    [InlineData("variable-delete")]
    [InlineData("step-start")]
    [InlineData("step-complete")]
    [InlineData("sleep")]
    [InlineData("signal-wait")]
    [InlineData("child-wait")]
    [InlineData("child-start")]
    [InlineData("note")]
    [InlineData("state-reset")]
    public async Task A_write_behind_a_reclaim_is_refused(string write)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no write waits on a reclaim.");
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);
        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            NamespaceId,
            "add-numbers",
            job,
            await ChaosSpecHelpers.WorkerIdAsync(Db, NamespaceId, ct),
            ct
        );
        var (act, statement) = await PrepareAsync(attempt, write, ct);
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, job.JobId, ct);
        var before = await HandlerRows.RenderAsync(Services, job.JobId, withState: false, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var reclaim = await BeginReclaimAsync(connection, ct);
        var writing = act();
        await LockWaitProbe.WaitAsync(Db, statement, LockWait.Row, writing, reclaim, ct);
        await reclaim.CommitAsync(ct);

        await Assert.ThrowsAsync<ExecutionFencedException>(() => writing);
        Assert.True(attempt.Ctx.Fenced);
        Assert.Equal(before, await HandlerRows.RenderAsync(Services, job.JobId, withState: false, ct));
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(job.JobId, ct)).Status);
    }

    // What the attempt did while it held the job, and the write it makes after the reclaim took the job, with a fragment
    // of the statement that write waits in.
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
                // The step is started while the attempt holds the job, and its body ends once the reclaim holds the row.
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
