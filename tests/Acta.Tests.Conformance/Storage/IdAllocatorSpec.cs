using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Storage;

/// <summary>
/// What the shared model assumes of a provider's id allocator (docs/architecture-decisions.md, "Provider contract"): a
/// lane's job ids rise in the order its enqueues commit, because a lane runs its members in job-id order, and a job's
/// events take ids in the order they were written, because the alert projector orders events of one stamp by id.
/// </summary>
[ConformanceSpec(
    "storage.id-allocator",
    "Job ids follow a lane's commits and event ids a job's writes",
    Area = "Storage",
    Contract = "A lane's job ids rise in the order its enqueues commit, and a job's event ids in the order its events were written."
)]
[Deploys("flaky-recover", "lane-step")]
public sealed class IdAllocatorSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<IdAllocatorSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "Of two sessions enqueueing into one lane, the one that commits later takes the higher id and runs second")]
    public async Task A_lane_takes_its_ids_in_commit_order()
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

        Assert.True(b.JobId > a.JobId, $"the enqueue that committed later took id {b.JobId}, below {a.JobId}");
        var follower = (await Jobs.GetAsync(b, ct))!;
        Assert.Equal(JobStatusCode.Blocked, follower.Status);
        Assert.Equal(a.JobRef, follower.BlockedBehindJobRef);
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, b.JobId, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(a, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(b, ct));
        Assert.Equal(["a", "b"], LaneProbes.Ran(TestNamespace));
    }

    [Fact(DisplayName = "A job's events take ids in the order they were written, so a success after a failure closes its alert")]
    public async Task A_success_after_a_failure_closes_its_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        FlakyRecoverProbe.Reset(TestNamespace);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "flaky-recover", JobPayload.None), ct);
        await AlertTestOps.RunUntilAttemptsAsync(Runtime, job, () => FlakyRecoverProbe.Attempts(TestNamespace), 2, ct);

        // One pass reads the failure and the success at one aged stamp, which leaves their order to their ids.
        await AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, job.JobId, options: null, drain: null, ct);

        var failure = await ReadSingleEventAsync(job.JobId, EventCode.JobExecutionFailed, ct);
        var success = await ReadSingleEventAsync(job.JobId, EventCode.JobExecutionSucceeded, ct);
        Assert.Equal(failure.CreatedAtUtc, success.CreatedAtUtc);
        Assert.True(failure.Id < success.Id, $"the success took id {success.Id}, below the failure's {failure.Id}");
        var alert = Assert.Single(await ReadAlertsAsync(NamespaceId, ct));
        Assert.Equal(AlertKindCode.FirstFailure, alert.Kind);
        Assert.NotNull(alert.ResolvedAtUtc);
    }

    private EnqueueJobRequest Step(string lane, string label) =>
        new(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, label)), Lane: lane);
}
