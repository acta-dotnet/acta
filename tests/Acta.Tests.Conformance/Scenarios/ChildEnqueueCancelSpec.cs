using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A cancel walks the children it can read, so an enqueue of a child from outside a handler and a cancel of its parent
/// wait for each other on the parent's <c>jobs</c> row: the one that comes second decides on what the first committed.
/// Each fact makes one of them wait and then lets the first finish. SQLite runs one writer at a time, so the two never
/// overlap there.
/// </summary>
[ConformanceSpec(
    "children.enqueue-meets-cancel",
    "A child enqueue and a cancel of its parent wait for each other",
    Area = "Children",
    Contract = "A cancel waits for an open transaction that enqueued a child of the job and cancels that child, and a child enqueued behind the cancel is refused."
)]
[Deploys("echo")]
public sealed class ChildEnqueueCancelSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildEnqueueCancelSpec>>
{
    // Each fact holds a parent's rows locked until a cancel waits on them, which would stall parallel specs on those tables.
    protected override bool OwnSchema => true;

    [Theory(
        DisplayName = "A cancel waits for an open transaction that enqueued a child of the job, alone or in a batch, and cancels the child"
    )]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancel_waits_for_an_open_child_enqueue(bool batch)
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(Echo("parent"), ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var application = await connection.BeginTransactionAsync(ct);
        var child = batch
            ? (await Jobs.EnqueueJobsAsync(application, [Child(parent, "child"), Child(parent, "sibling")], ct)).Jobs[0]
            : await Jobs.EnqueueAsync(application, Child(parent, "child"), ct);
        var cancel = Jobs.CancelAsync(parent, ct: ct);
        await LockWaitProbe.WaitAsync(Db, CancelSql, LockWait.Row, cancel, application, ct);
        await application.CommitAsync(ct);

        Assert.Equal(ControlAction.Applied, (await cancel).Action);
        Assert.Equal([JobStatus.Cancelled, JobStatus.Cancelled], await ReadStatusesAsync([parent, child], ct));
    }

    [Theory(DisplayName = "A child enqueued behind a cancel of its parent, alone or in a batch, is refused and not stored")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_child_enqueued_behind_the_cancel_is_refused(bool batch)
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(Echo("parent"), ct);

        // The cancel holds the parent's state row and waits for its jobs row, where the enqueue then queues behind it.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs", "job_id", parent.JobId, ct);
        var cancel = Jobs.CancelAsync(parent, ct: ct);
        await LockWaitProbe.WaitAsync(Db, CancelSql, LockWait.Row, cancel, blocker, ct);
        Task enqueue = batch
            ? Jobs.EnqueueJobsAsync([Child(parent, "child"), Child(parent, "sibling")], ct)
            : Jobs.EnqueueAsync(Child(parent, "child"), ct);
        // The enqueue queues behind the cancel, not behind the blocker, so the spec's own schema tells its call from another spec's.
        await LockWaitProbe.WaitAsync(Db, $"{Db.Schema}.{(batch ? "enqueue_jobs" : "enqueue_job")}", LockWait.Row, enqueue, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await cancel).Action);
        var refusal = await Record.ExceptionAsync(() => enqueue);
        var children = await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct);
        // CockroachDB and YugabyteDB do not always serve a row's waiters in the order they came, so there the enqueue can
        // pass the cancel: what it enqueued is stored, and the cancel's walk cancels it.
        if (refusal is null && Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer != PgServer.PostgreSql)
        {
            Assert.NotEmpty(children);
            foreach (var child in children)
            {
                Assert.Equal(JobStatus.Cancelled, (await ReadJobAsync(child.Id, ct)).Status);
            }

            return;
        }

        Assert.Equal(EnqueueRejectionReason.ParentUnavailable, Assert.IsType<EnqueueRejectedException>(refusal).Reason);
        Assert.Empty(children);
    }

    // The cancel's statement that locks the job's rows.
    private string CancelSql => Db.Provider == DbProvider.SqlServer ? "@p_job_id" : "cancel_job_lock";

    private void SkipOnSqlite() =>
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so a cancel never meets an open enqueue.");

    // Due in an hour, so no claim takes a job while a fact runs.
    private EnqueueJobRequest Echo(string text) => new(TestNamespace, "echo", JobPayload.Json(new Echo(text)), DelaySeconds: 3600);

    private EnqueueJobRequest Child(EnqueueJobResponse parent, string text) => Echo(text) with { ParentJobId = parent.JobId };
}
