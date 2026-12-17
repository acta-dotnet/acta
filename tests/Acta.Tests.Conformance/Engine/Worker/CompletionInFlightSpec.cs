using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// A completion holds its job's state row from the statement that locks it to its commit, so a transaction that would
/// take the job from that attempt meets a held row: a reclaim of the attempt's expired lease passes it by, and a cancel
/// waits for it. Both then find the job as the completion landed it. The completion here is a child's, stopped at its
/// parent's latch, which it takes after its own row. SQLite runs one writer at a time, so nothing overlaps there.
/// </summary>
[ConformanceSpec(
    "execution.completion-in-flight",
    "A reclaim or a cancel that meets a completion in flight leaves its outcome",
    Area = "Execution",
    Contract = "A reclaim passes by a job whose completion holds its row and a cancel waits for that completion and is refused, so the job ends as the completion landed it."
)]
[Deploys("add-numbers")]
public sealed class CompletionInFlightSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CompletionInFlightSpec>>
{
    // Each fact holds a completion's transaction open: the child's state row, its parent's and the parent's latch,
    // which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "A reclaim passes by a job whose completion is in flight, and the completion lands uncharged")]
    public async Task A_reclaim_passes_by_a_completion_in_flight()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        await using var held = await HoldCompletionAsync(leaseExpired: true, ct);

        // The reclaim must return while the completion holds the row: one that waited for it would not return before the
        // gate ends, and the bound is only a hang guard.
        var reclaim = await Execution
            .ReclaimStuckJobsAsync(NamespaceId, releasedWorkerIds: null, after: default, ct)
            .WaitAsync(SpecWaits.Gate, ct);
        await held.Gate.RollbackAsync(ct);

        Assert.Equal(0, reclaim.Reclaimed);
        Assert.Equal(CompleteExecutionsAction.Completed, (await held.Completing).Action);
        var state = await ReadJobAsync(held.Child.JobId, ct);
        Assert.Equal(JobStatus.Succeeded, state.Status);
        Assert.Equal(0, state.FailureCount);
    }

    [Fact(DisplayName = "A cancel that waited on a job's completion is refused, and the job stays succeeded")]
    public async Task A_cancel_behind_a_completion_in_flight_is_refused()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        await using var held = await HoldCompletionAsync(leaseExpired: false, ct);

        var cancel = Jobs.CancelAsync(held.Child, ct: ct);
        await LockWaitProbe.WaitAsync(Db, Db.Provider == DbProvider.SqlServer ? "@p_job_id" : "cancel_job_lock", LockWait.Row, cancel, ct);
        await held.Gate.RollbackAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, (await held.Completing).Action);
        Assert.Equal(ControlAction.Rejected, (await cancel).Action);
        Assert.Equal(JobStatus.Succeeded, (await ReadJobAsync(held.Child.JobId, ct)).Status);
    }

    // A child's completion stopped at its parent's latch, holding the child's state row until the gate ends. A lease a
    // reclaim is to find expired is expired first, since the held row takes no write.
    private async Task<HeldCompletion> HoldCompletionAsync(bool leaseExpired, CancellationToken ct)
    {
        var parent = await Jobs.EnqueueAsync(Request(), ct);
        var child = await Jobs.EnqueueAsync(Request() with { ParentJobId = parent.JobId }, ct);
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, NamespaceId, ct);
        Assert.Single(await Execution.ClaimJobAsync(NamespaceId, workerId, ClaimedAttempt.LeaseTtlSeconds, parent.JobId, ct));
        var claimed = Assert.Single(await Execution.ClaimJobAsync(NamespaceId, workerId, ClaimedAttempt.LeaseTtlSeconds, child.JobId, ct));
        await Db.ExecuteRawAsync(
            "INSERT INTO {schema}.checkpoints (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code)"
                + " VALUES (@p_id, 50 /* CheckpointKind.Child */, @p_name, 10 /* CheckpointStatus.Pending */)",
            ct,
            ("@p_id", parent.JobId),
            ("@p_name", RaiseChildLatch.Name(child.JobRef.Value))
        );
        if (leaseExpired)
        {
            await ChaosSpecHelpers.ExpireLeaseAsync(Db, child.JobId, ct);
        }

        var connection = await Db.OpenConnectionAsync(ct);
        var gate = await RowLockGate.HoldAsync(Db, connection, "checkpoints", "job_id", parent.JobId, ct);
        var completing = Execution.CompleteAsync(workerId, CompletionTestOps.Landing(claimed), ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completing, gate, ct);
        return new HeldCompletion(child, completing, connection, gate);
    }

    private void SkipOnSqlite() =>
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so nothing meets a completion in flight.");

    private EnqueueJobRequest Request() => new(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)));

    private sealed record HeldCompletion(
        EnqueueJobResponse Child,
        Task<CompleteExecutionsRow> Completing,
        DbConnection Connection,
        DbTransaction Gate
    ) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Gate.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }
}
