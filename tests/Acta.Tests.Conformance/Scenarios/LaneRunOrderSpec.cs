using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A lane runs its members in enqueue order, which is their position in the lane, whatever order their job ids rise
/// in. Each path below meets a lane where two members had their positions swapped: the one enqueued later, with the
/// higher id, is the older by position, as on a database whose ids do not follow commit order. A rule that read job ids
/// would pick the other member.
/// </summary>
[ConformanceSpec(
    "lanes.run-order",
    "A lane runs its members in enqueue order",
    Area = "Lanes",
    Contract = "A laned job takes its lane's next position at enqueue, and every promotion, verb, repair, and read orders a lane's members by position, never by job id."
)]
[Deploys("lane-defined", "lane-doomed", "lane-step")]
public sealed class LaneRunOrderSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<LaneRunOrderSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "Of two sessions enqueueing into one lane, the one that commits later takes the higher position and runs second")]
    public async Task A_lane_takes_its_positions_in_commit_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        // The lane exists and is idle before either session starts, so the second enqueue meets the first's lock on it.
        var seed = await Jobs.EnqueueAsync(Step(lane, "seed"), ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(seed, ct: ct)).Action);

        await using var firstConnection = await Db.OpenConnectionAsync(ct);
        await using var first = await firstConnection.BeginTransactionAsync(ct);
        var a = await Jobs.EnqueueAsync(first, Step(lane, "a"), ct);
        var later = Task.Run(
            async () =>
            {
                await using var connection = await Db.OpenConnectionAsync(ct);
                await using var second = await connection.BeginTransactionAsync(ct);
                var job = await Jobs.EnqueueAsync(second, Step(lane, "b"), ct);
                await second.CommitAsync(ct);
                return job;
            },
            ct
        );
        // SQLite's one writer holds the second session at its BEGIN IMMEDIATE, which no session view shows.
        if (Db.Provider != DbProvider.Sqlite)
        {
            await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, later, first, ct);
        }
        await first.CommitAsync(ct);
        var b = await later;

        Assert.True(await PositionAsync(b, ct) > await PositionAsync(a, ct), "the enqueue that committed later took the lower position");
        var follower = (await Jobs.GetAsync(b, ct))!;
        Assert.Equal(JobStatusCode.Blocked, follower.Status);
        Assert.Equal(a.JobRef, follower.BlockedBehindJobRef);
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, b.JobId, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(a, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(b, ct));
        Assert.Equal(["a", "b"], LaneProbes.Ran(TestNamespace));
    }

    [Fact(DisplayName = "An open enqueue holds its lane against the head's completion, which then promotes the new member")]
    public async Task An_open_enqueue_holds_the_lane_against_a_completion()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite's one writer cannot hold an enqueue open beside a completion.");
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var complete = await StartedAsync(await Jobs.EnqueueAsync(Step(lane, "a"), ct), ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var enqueue = await connection.BeginTransactionAsync(ct);
        var follower = await Jobs.EnqueueAsync(enqueue, Step(lane, "b"), ct);
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, enqueue, ct);
        await enqueue.CommitAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        Assert.Equal(JobStatusCode.Ready, await StatusAsync(follower, ct));
    }

    [Fact(DisplayName = "A completion holding its lane holds an enqueue into it, which then lands Ready")]
    public async Task A_completion_holds_the_lane_against_an_enqueue()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite's one writer cannot hold a completion open beside an enqueue.");
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);
        var complete = await StartedAsync(head, ct);

        // Holding the head's state row stops its completion after the lane lock, which the completion takes first.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = blocker;
            cmd.CommandText =
                Db.Provider == DbProvider.SqlServer
                    ? $"SELECT job_id FROM {Db.Qualify("jobs_state")} WITH (UPDLOCK, ROWLOCK) WHERE job_id = {head.JobId}"
                    : $"SELECT job_id FROM {Db.Qualify("jobs_state")} WHERE job_id = {head.JobId} FOR UPDATE";
            Assert.NotNull(await cmd.ExecuteScalarAsync(ct));
        }
        var completion = complete();
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, blocker, ct);
        var enqueue = Jobs.EnqueueAsync(Step(lane, "b"), ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, enqueue, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        Assert.Equal(JobStatusCode.Ready, await StatusAsync(await enqueue, ct));
    }

    [Fact(DisplayName = "A batch's rows of a lane take the positions after the lane's members, in batch order")]
    public async Task A_batch_takes_the_next_positions_in_batch_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var other = Unique("other");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);

        var batch = (await Jobs.EnqueueJobsAsync([Step(lane, "b"), Step(other, "x"), Step(lane, "c")], ct)).Jobs;

        // Batch order and id order agree inside one batch, so this pins the numbering, not a rule that reads ids.
        long[] positions = [await PositionAsync(head, ct), await PositionAsync(batch[0], ct), await PositionAsync(batch[2], ct)];
        Assert.Equal([1L, 2L, 3L], positions);
        Assert.Equal(1L, await PositionAsync(batch[1], ct));
        Assert.Equal(JobStatusCode.Blocked, await StatusAsync(batch[0], ct));
        Assert.Equal(JobStatusCode.Ready, await StatusAsync(batch[1], ct));
    }

    [Fact(DisplayName = "A completing head hands its lane to the first follower by position")]
    public async Task A_completion_promotes_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(TestNamespace, head.JobId, ct));

        await AssertHandedToAsync(older, younger, ct);
    }

    [Fact(DisplayName = "A cancelled head hands its lane to the first follower by position")]
    public async Task A_cancel_promotes_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(head, ct: ct)).Action);

        await AssertHandedToAsync(older, younger, ct);
    }

    [Fact(DisplayName = "A paused head hands its lane to a member older by position that waits Blocked below it")]
    public async Task A_pause_promotes_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);
        var younger = await Jobs.EnqueueAsync(Step(lane, "b"), ct);
        var older = await Jobs.EnqueueAsync(Step(lane, "c"), ct);
        // The member with the highest id takes the head's position, older than the running head, as a restart leaves one.
        await SwapPositionsAsync(head, older, ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(head, ct: ct)).Action);

        await AssertHandedToAsync(older, younger, ct);
    }

    [Fact(DisplayName = "The recovery pass repairs a lane whose first member by position is Blocked, past a paused younger one")]
    public async Task The_repair_reads_the_head_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);
        // By id the paused younger follower is the head and holds the lane; by position the older one is, and it is stranded.
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(younger, ct: ct)).Action);
        await JobStateStaging.SetStatusAsync(Db, head.JobId, JobStatusCode.Succeeded, ct);

        await Services.GetRequiredService<RecoveryPass>().RunAsync(NamespaceId, TestNamespace, releasedWorkerIds: null, ct);

        Assert.Equal(JobStatusCode.Ready, await StatusAsync(older, ct));
        Assert.Equal(JobStatusCode.Paused, await StatusAsync(younger, ct));
    }

    [Fact(DisplayName = "A head reclaimed to Failed hands its lane to the first follower by position")]
    public async Task A_reclaim_promotes_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync((lane, label) => Request("lane-doomed", new LaneDoomedStep(lane, label), lane), ct);
        // One attempt already spent of lane-doomed's two, and its lease long gone: the reclaim fails the head for good.
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = 50 /* JobStatusCode.Executing */, leased_by_worker_id = @p_worker, "
                + "lease_expires_at_utc = @p_expires, failure_count = 1 WHERE job_id = @p_id",
            ct,
            ("@p_worker", JobStateStaging.StagedWorkerId),
            ("@p_expires", DateTime.UtcNow.AddMinutes(-5)),
            ("@p_id", head.JobId)
        );

        await RecoverySweep.ReclaimAtLeastOneAsync(Services, NamespaceId, ct);

        Assert.Equal(JobStatusCode.Failed, await StatusAsync(head, ct));
        await AssertHandedToAsync(older, younger, ct);
    }

    [Fact(DisplayName = "Retiring the head's definition hands its lane to the first follower by position")]
    public async Task A_retire_promotes_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await Jobs.EnqueueAsync(Step(lane, "a"), ct);
        var younger = await Jobs.EnqueueAsync(Request("lane-defined", new LaneDefinedStep("b"), lane), ct);
        var older = await Jobs.EnqueueAsync(Request("lane-defined", new LaneDefinedStep("c"), lane), ct);
        await SwapPositionsAsync(younger, older, ct);

        var definition = (await Operations.Definitions.GetAsync(TestNamespace, "lane-step", ct))!;
        var retired = await Operations.Definitions.RetireAsync(TestNamespace, "lane-step", definition.Version, "tester", "retired", ct);

        Assert.Equal(ControlAction.Applied, retired.Action);
        Assert.Equal(JobStatusCode.Cancelled, await StatusAsync(head, ct));
        await AssertHandedToAsync(older, younger, ct);
    }

    [Fact(DisplayName = "A resumed follower runs when no member older by position is unfinished")]
    public async Task A_resume_reads_older_members_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(older, ct: ct)).Action);
        await JobStateStaging.SetStatusAsync(Db, head.JobId, JobStatusCode.Succeeded, ct);

        Assert.Equal(JobStatusCode.Ready, (await Jobs.ResumeAsync(older, ct: ct)).Status);
        Assert.Equal(JobStatusCode.Blocked, await StatusAsync(younger, ct));
    }

    [Fact(DisplayName = "A restarted member keeps its place: it runs ahead of a younger member by position")]
    public async Task A_restart_reads_older_members_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(older, ct: ct)).Action);
        await JobStateStaging.SetStatusAsync(Db, head.JobId, JobStatusCode.Succeeded, ct);

        Assert.Equal(JobStatusCode.Ready, (await Jobs.RestartAsync(older, ct: ct)).Status);
        Assert.Equal(JobStatusCode.Blocked, await StatusAsync(younger, ct));
    }

    [Fact(DisplayName = "A rescheduled follower runs when no member older by position is unfinished")]
    public async Task A_reschedule_reads_older_members_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);
        await JobStateStaging.SetStatusAsync(Db, head.JobId, JobStatusCode.Succeeded, ct);

        Assert.Equal(JobStatusCode.Ready, (await Jobs.RescheduleAsync(older, DateTime.UtcNow.AddMinutes(-1), ct: ct)).Status);
        Assert.Equal(JobStatusCode.Blocked, await StatusAsync(younger, ct));
    }

    [Fact(DisplayName = "A Blocked follower names the member older by position that it waits behind")]
    public async Task A_read_names_the_older_member_by_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var (head, younger, older) = await LaneAsync(Step, ct);
        await JobStateStaging.SetStatusAsync(Db, head.JobId, JobStatusCode.Succeeded, ct);

        Assert.Equal(older.JobRef, (await Jobs.GetAsync(younger, ct))!.BlockedBehindJobRef);
        Assert.Null((await Jobs.GetAsync(older, ct))!.BlockedBehindJobRef);
    }

    // A head and two Blocked followers in a lane of the test's own, the followers' positions then swapped.
    private async Task<(EnqueueJobResponse Head, EnqueueJobResponse Younger, EnqueueJobResponse Older)> LaneAsync(
        Func<string, string, EnqueueJobRequest> head,
        CancellationToken ct
    )
    {
        var lane = Unique("orders");
        var first = await Jobs.EnqueueAsync(head(lane, "a"), ct);
        var younger = await Jobs.EnqueueAsync(Step(lane, "b"), ct);
        var older = await Jobs.EnqueueAsync(Step(lane, "c"), ct);
        await SwapPositionsAsync(younger, older, ct);
        return (first, younger, older);
    }

    // Claims and starts the job as this namespace's worker and hands back its completion, unsent.
    private async Task<Func<Task<CompleteExecutionsRow>>> StartedAsync(EnqueueJobResponse job, CancellationToken ct)
    {
        var store = Services.GetRequiredService<ExecutionOperations>();
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.LeaseTtlSeconds;
        var worker = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == NamespaceId).SingleOrDefaultAsync(ct);
        var workerId = Assert.IsType<WorkerEntity>(worker).Id;
        var claimed = Assert.Single(await store.ClaimJobAsync(NamespaceId, workerId, leaseTtl, job.JobId, ct));
        return () => store.CompleteAsync(workerId, CompletionTestOps.Landing(claimed), ct);
    }

    private async Task SwapPositionsAsync(EnqueueJobResponse a, EnqueueJobResponse b, CancellationToken ct)
    {
        var (atA, atB) = (await PositionAsync(a, ct), await PositionAsync(b, ct));
        await Db.From<JobStateEntity>().Where(r => r.Id == a.JobId).UpdateOnlyAsync(() => new JobStateEntity { LanePosition = atB }, ct);
        await Db.From<JobStateEntity>().Where(r => r.Id == b.JobId).UpdateOnlyAsync(() => new JobStateEntity { LanePosition = atA }, ct);
    }

    private async Task AssertHandedToAsync(EnqueueJobResponse older, EnqueueJobResponse younger, CancellationToken ct)
    {
        Assert.Equal(JobStatusCode.Ready, await StatusAsync(older, ct));
        Assert.Equal(JobStatusCode.Blocked, await StatusAsync(younger, ct));
    }

    private async Task<long> PositionAsync(EnqueueJobResponse job, CancellationToken ct) =>
        Assert.NotNull((await ReadJobAsync(job.JobId, ct)).JobState.LanePosition);

    private async Task<JobStatusCode> StatusAsync(EnqueueJobResponse job, CancellationToken ct) =>
        (await ReadJobAsync(job.JobId, ct)).Status;

    private EnqueueJobRequest Step(string lane, string label) => Request("lane-step", new LaneStep(lane, label), lane);

    private EnqueueJobRequest Request<TInput>(string jobName, TInput input, string lane)
        where TInput : notnull => new(TestNamespace, jobName, JobPayload.Json(input), Lane: lane);
}
