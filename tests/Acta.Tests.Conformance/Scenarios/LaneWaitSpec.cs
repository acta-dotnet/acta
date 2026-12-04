using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A call that waited on a lane's holder decides on the lane's members as that holder committed them. Each fact stops
/// the holder on a row a blocker holds, after the holder took the lane, starts the waiter, which then queues on the lane,
/// and releases the blocker. SQLite runs one writer at a time, so no call waits there on another that holds a lane.
/// </summary>
[ConformanceSpec(
    "lanes.wait",
    "A call that waited on a lane reads what its holder committed",
    Area = "Lanes",
    Contract = "An enqueue or completion that waited on a lane decides Ready, Blocked, and promotion on the lane's members as the lane's holder committed them."
)]
[Deploys("lane-defined", "lane-doomed", "lane-step")]
public sealed class LaneWaitSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<LaneWaitSpec>>
{
    // Facts hold jobs_state, workers, or lane rows locked until another session waits on them, which would
    // stall parallel specs on those tables (and lets CockroachDB scope row probes by schema).
    protected override bool OwnSchema => true;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "An enqueue that waited on a cancel of the lane's running member lands Ready")]
    public async Task An_enqueue_behind_a_cancel_of_the_runner_lands_ready()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);
        await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", head.JobId, ct);
        var cancel = Jobs.CancelAsync(head, ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("cancel_job"), LockWait.Row, cancel, blocker, ct);
        var enqueue = Jobs.EnqueueAsync(Step(lane, "b"), ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, enqueue, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await cancel).Action);
        Assert.Equal([JobStatusCode.Ready], await ReadStatusesAsync([await enqueue], ct));
    }

    [Fact(DisplayName = "An enqueue that waited on a recovery pass failing the lane's running member lands Ready")]
    public async Task An_enqueue_behind_a_reclaim_of_the_runner_lands_ready()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Request("lane-doomed", new LaneDoomedStep(lane, "a"), lane), ct);
        await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);
        // One attempt already spent of lane-doomed's two, and the lease gone: the reclaim fails the head for good.
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET lease_expires_at_utc = @p_expires, failure_count = 1 WHERE job_id = @p_id",
            ct,
            ("@p_expires", DateTime.UtcNow.AddMinutes(-5)),
            ("@p_id", head.JobId)
        );

        // The reclaim takes the lanes first and the stuck rows' workers next.
        await using var connection = await Db.OpenConnectionAsync(ct);
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, NamespaceId, ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "workers", "worker_id", workerId, ct);
        var reclaim = Services
            .GetRequiredService<ExecutionOperations>()
            .ReclaimStuckJobsAsync(NamespaceId, releasedWorkerIds: null, after: default, ct);
        await LockWaitProbe.WaitAsync(Db, "reclaim_stuck_jobs", LockWait.Row, reclaim, blocker, ct);
        var enqueue = Jobs.EnqueueAsync(Step(lane, "b"), ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, enqueue, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(1, (await reclaim).Reclaimed);
        Assert.Equal([JobStatusCode.Failed, JobStatusCode.Ready], await ReadStatusesAsync([head, await enqueue], ct));
    }

    [Fact(DisplayName = "An enqueue that waited on an open batch into its lane lands Blocked behind the batch")]
    public async Task An_enqueue_behind_an_open_batch_lands_blocked()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        // The lane exists and is idle, so the enqueue meets the batch's lock on it rather than its uncommitted insert.
        var seed = await Jobs.EnqueueAsync(Step(lane, "seed"), ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(seed, ct: ct)).Action);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var open = await connection.BeginTransactionAsync(ct);
        var rows = (await Jobs.EnqueueJobsAsync(open, [Step(lane, "a"), Step(lane, "b")], ct)).Jobs;
        var enqueue = Jobs.EnqueueAsync(Step(lane, "c"), ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, enqueue, open, ct);
        await open.CommitAsync(ct);

        var later = (await Jobs.GetAsync(await enqueue, ct))!;
        Assert.Equal((JobStatusCode.Blocked, rows[0].JobRef), (later.Status, later.BlockedBehindJobRef));
        Assert.Equal([JobStatusCode.Ready], await ReadStatusesAsync([rows[0]], ct));
    }

    [Fact(DisplayName = "A cancel that waited on an open enqueue leaves the lane counting on from that enqueue's position")]
    public async Task A_cancel_behind_an_open_enqueue_keeps_its_position()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);
        await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);

        // The open enqueue takes the lane's next position.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var open = await connection.BeginTransactionAsync(ct);
        var follower = await Jobs.EnqueueAsync(open, Step(lane, "b"), ct);
        var cancel = Jobs.CancelAsync(head, ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("cancel_job"), LockWait.Row, cancel, open, ct);
        await open.CommitAsync(ct);
        await cancel;

        var next = await Jobs.EnqueueAsync(Step(lane, "c"), ct);
        Assert.Equal(
            await JobStateStaging.LanePositionAsync(Db, follower.JobId, ct) + 1,
            await JobStateStaging.LanePositionAsync(Db, next.JobId, ct)
        );
        Assert.Equal([JobStatusCode.Ready], await ReadStatusesAsync([follower], ct));
    }

    [Fact(DisplayName = "A completion that waited on a restart of an older member hands the lane to that member")]
    public async Task A_completion_behind_a_restart_promotes_the_restarted_member()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var older = await Jobs.EnqueueAsync(Step(lane, "w"), ct);
        var head = await Jobs.EnqueueAsync(Step(lane, "x"), ct);
        var younger = await Jobs.EnqueueAsync(Step(lane, "y"), ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(older, ct: ct)).Action);
        var complete = await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", older.JobId, ct);
        var restart = Jobs.RestartAsync(older, ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("restart_job"), LockWait.Row, restart, blocker, ct);
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal((ControlAction.Applied, JobStatusCode.Blocked), ((await restart).Action, (await restart).Status));
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        Assert.Equal([JobStatusCode.Ready, JobStatusCode.Blocked], await ReadStatusesAsync([older, younger], ct));
    }

    [Theory(DisplayName = "A completion that waited on a resume or a reschedule of an older paused member hands the lane to that member")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_completion_behind_a_resume_or_reschedule_promotes_the_member(bool reschedule)
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        // A running head, an older member Paused ahead of it by position, and a younger member Blocked behind it.
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "x"), ct);
        var older = await Jobs.EnqueueAsync(Step(lane, "w"), ct);
        var younger = await Jobs.EnqueueAsync(Step(lane, "y"), ct);
        var complete = await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(older, ct: ct)).Action);
        await JobStateStaging.SwapLanePositionsAsync(Db, head.JobId, older.JobId, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", older.JobId, ct);
        async Task<IJobControlResponse> VerbAsync() =>
            reschedule ? await Jobs.RescheduleAsync(older, DateTime.UtcNow.AddMinutes(-1), ct: ct) : await Jobs.ResumeAsync(older, ct: ct);
        var verb = VerbAsync();
        await LockWaitProbe.WaitAsync(Db, VerbSql(reschedule ? "reschedule_job" : "resume_job"), LockWait.Row, verb, blocker, ct);
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal((ControlAction.Applied, JobStatusCode.Blocked), ((await verb).Action, (await verb).Status));
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        Assert.Equal([JobStatusCode.Ready, JobStatusCode.Blocked], await ReadStatusesAsync([older, younger], ct));
    }

    [Fact(DisplayName = "A completion that waited on a pause of the next member leaves that member Paused, holding its place")]
    public async Task A_completion_behind_a_pause_promotes_nothing()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "x"), ct);
        var next = await Jobs.EnqueueAsync(Step(lane, "y"), ct);
        var last = await Jobs.EnqueueAsync(Step(lane, "z"), ct);
        var complete = await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", next.JobId, ct);
        var pause = Jobs.PauseAsync(next, ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("pause_job"), LockWait.Row, pause, blocker, ct);
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await pause).Action);
        var landed = await completion;
        Assert.Equal((CompleteExecutionsAction.Completed, false), (landed.Action, landed.LanePromoted));
        Assert.Equal([JobStatusCode.Paused, JobStatusCode.Blocked], await ReadStatusesAsync([next, last], ct));
    }

    [Fact(DisplayName = "A completion that waited on a retire pass cancelling an older parked member hands the lane on")]
    public async Task A_completion_behind_a_retire_pass_promotes_the_next_member()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "x"), ct);
        var parked = await Jobs.EnqueueAsync(Request("lane-defined", new LaneDefinedStep("w"), lane), ct);
        var younger = await Jobs.EnqueueAsync(Step(lane, "y"), ct);
        var complete = await CompletionTestOps.StartedAsync(Services, NamespaceId, head, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(parked, ct: ct)).Action);
        // The parked member of the definition retired below is the oldest by position.
        await JobStateStaging.SwapLanePositionsAsync(Db, head.JobId, parked.JobId, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "jobs_state", "job_id", parked.JobId, ct);
        var definition = (await Jobs.Definitions.GetAsync(TestNamespace, "lane-defined", ct))!;
        var retire = Jobs.As("tester").Definitions.RetireAsync(TestNamespace, "lane-defined", definition.Version, "retired", ct);
        var passSql = Db.Provider == DbProvider.SqlServer ? "@p_pass_size" : "cancel_definition_jobs_slice";
        await LockWaitProbe.WaitAsync(Db, passSql, LockWait.Row, retire, blocker, ct);
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await retire).Action);
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        Assert.Equal([JobStatusCode.Cancelled, JobStatusCode.Ready], await ReadStatusesAsync([parked, younger], ct));
    }

    // A verb's statement that locks the job's rows after its lane.
    private string VerbSql(string stem) => Db.Provider == DbProvider.SqlServer ? "@p_job_id" : stem + "_lock";

    private void SkipOnSqlite() =>
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no call waits on a lane another holds.");

    private EnqueueJobRequest Step(string lane, string label) => Request("lane-step", new LaneStep(lane, label), lane);

    private EnqueueJobRequest Request<TInput>(string jobName, TInput input, string lane)
        where TInput : notnull => new(TestNamespace, jobName, JobPayload.Json(input), Lane: lane);
}
