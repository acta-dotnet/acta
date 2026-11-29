using System.Data;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Jobs;

/// <summary>
/// PostgreSQL answers a statement from the snapshot it began with, and a row lock it waited for does not refresh the
/// other rows it joined. An enqueue that waited must not act on what it read before the wait.
/// </summary>
[Deploys("add-numbers")]
public sealed class PgEnqueueSnapshotTests : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgEnqueueSnapshotTests>>
{
    private static readonly JobPayload Payload = JobPayload.Json(new AddNumbers(1, 2));

    [Theory(DisplayName = "A child or a batch of children enqueued behind their parent's cancel is refused once the cancel commits")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_enqueue_that_waited_on_a_cancel_reads_the_cancelled_parent(bool batch)
    {
        var ct = TestContext.Current.CancellationToken;
        // The parent heads a lane, so its cancel, once it has cancelled the parent, waits to promote the follower, whose row
        // a blocker holds, while it holds the parent's rows.
        var lane = Unique("parents");
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, Lane: lane), ct);
        var follower = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, Lane: lane), ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", follower.JobId, ct);
        var cancel = Jobs.CancelAsync(parent, ct: ct);
        await LockWaitProbe.WaitAsync(Db, "cancel_job_decision", LockWait.Row, cancel, blocker, ct);

        var child = new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, ParentJobId: parent.JobId);
        Task enqueue = batch ? Jobs.EnqueueJobsAsync([child, child], ct) : Jobs.EnqueueAsync(child, ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, enqueue, ct);
        await blocker.RollbackAsync(ct);
        Assert.Equal(ControlAction.Applied, (await cancel).Action);

        // The cancel's walk of the parent's children ran, or will run, without these: none may exist.
        var refused = await Assert.ThrowsAsync<EnqueueRejectedException>(() => enqueue);
        Assert.Equal(EnqueueRejectionReason.ParentUnavailable, refused.Reason);
        Assert.Empty(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));
    }

    [Fact(
        DisplayName = "A deduplicated enqueue under REPEATABLE READ that meets a key committed since its snapshot fails as a serialization error"
    )]
    public async Task A_repeatable_read_enqueue_cannot_answer_a_key_it_cannot_see()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("rr-key");
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var cmd = connection.CreateCommand())
        {
            // Reading a table pins the snapshot on servers that defer it until first table access.
            cmd.Transaction = transaction;
            cmd.CommandText = $"SELECT 1 FROM {Db.Qualify("namespaces")} WHERE namespace_name = @ns";
            var ns = cmd.CreateParameter();
            ns.ParameterName = "@ns";
            ns.Value = TestNamespace;
            cmd.Parameters.Add(ns);
            await cmd.ExecuteScalarAsync(ct);
        }

        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, IdempotencyKey: key), ct);

        // The key exists and this transaction cannot see it: neither a second job nor the first one's id is an honest
        // answer, so the caller retries its transaction, as for any serialization failure.
        var failed = await Assert.ThrowsAnyAsync<Exception>(() =>
            Jobs.EnqueueAsync(transaction, new EnqueueJobRequest(TestNamespace, "add-numbers", Payload, IdempotencyKey: key), ct)
        );
        Assert.Equal("40001", Assert.IsType<Npgsql.PostgresException>(failed).SqlState);
    }
}
