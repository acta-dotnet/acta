using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// The recovery pass repairs a stranded lane, one whose first unfinished member is Blocked, so
/// nothing ahead of it will ever settle and promote it. A lane whose head is live, even when that head
/// is held Paused or Suspended, is left alone.
/// </summary>
[ConformanceSpec(
    "lanes.stranded-repair",
    "The recovery pass releases the Blocked head of a stranded lane",
    Area = "Lanes",
    Contract = "A recovery pass promotes the lowest Blocked member of a lane with no live head, records why, and wakes the namespace, leaving lanes with a live head alone."
)]
[Deploys("lane-step")]
public sealed class LaneRepairSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<LaneRepairSpec>>
{
    private readonly RecordingWakeup _wakeups = new();

    // A pass draws its start over the range of the namespace's lane ids and leaves out the lanes just before it, so a
    // lane before a wide gap in the ids is left out often. On a server no other class's lanes open such a gap here; on
    // SQLite this class shares its schema all the same.
    protected override bool OwnSchema => true;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        // Registered ahead of AddActa's TryAddSingleton, so the pass publishes through the recorder.
        services.AddSingleton<IWorkerWakeup>(_wakeups);
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(DisplayName = "A lane whose head was hand-set to Succeeded is repaired by one pass, with its event and a wake")]
    public async Task Stranded_lane_is_repaired_by_one_pass()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);
        var last = await StepAsync("orders", "c", ct);
        await SetStatusAsync(head, JobStatus.Succeeded, ct);
        var before = _wakeups.Published.Count;

        await PassAsync(ct);

        Assert.Equal(JobStatus.Ready, await StatusAsync(follower, ct));
        Assert.Equal(JobStatus.Blocked, await StatusAsync(last, ct));
        var repaired = await ReadSingleEventAsync(follower.JobId, EventCode.JobResumed, ct);
        Assert.Equal(EventReason.LaneRepaired, EventDetail(repaired, "reason"));
        Assert.Null(repaired.Actor);
        Assert.Contains(_wakeups.Published.Skip(before), c => c.Kind == WorkerWakeupChannelKind.WorkerNamespace);
    }

    [Fact(DisplayName = "A lane with a Ready head is left untouched by the pass")]
    public async Task Healthy_lane_is_untouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);

        await PassAsync(ct);

        await AssertUntouchedAsync(follower, ct);
    }

    [Fact(DisplayName = "A lane whose head is Paused or Suspended is held, not stranded, and the pass leaves it")]
    public async Task Held_head_is_not_repaired()
    {
        var ct = TestContext.Current.CancellationToken;
        var paused = await StepAsync("paused-lane", "a", ct);
        var behindPaused = await StepAsync("paused-lane", "b", ct);
        var suspended = await StepAsync("suspended-lane", "a", ct);
        var behindSuspended = await StepAsync("suspended-lane", "b", ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(paused, ct: ct)).Action);
        await SetStatusAsync(suspended, JobStatus.Suspended, ct);

        await PassAsync(ct);

        await AssertUntouchedAsync(behindPaused, ct);
        await AssertUntouchedAsync(behindSuspended, ct);
    }

    [Fact(DisplayName = "A pass in another namespace leaves this namespace's stranded lane alone")]
    public async Task Pass_in_another_namespace_leaves_the_lane_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);
        await SetStatusAsync(head, JobStatus.Succeeded, ct);
        var otherName = Unique("other");
        var otherId = await new ActaTestSeeder(Db).SeedJobNamespaceAsync(otherName, "test", ct);

        await Services.GetRequiredService<RecoveryPass>().RunAsync(otherId, otherName, releasedWorkerIds: null, ct);

        await AssertUntouchedAsync(follower, ct);
    }

    [Fact(DisplayName = "One pass repairs at most a hundred stranded lanes of the thousand it visits")]
    public async Task One_pass_is_capped()
    {
        var ct = TestContext.Current.CancellationToken;
        // More stranded lanes than the pass visits, so its whole window is stranded and only the cap binds.
        var followers = await StrandAsync("cap", 1100, ct);

        await PassAsync(ct);

        Assert.Equal(100, await CountReadyAsync(followers, ct));
    }

    [Fact(DisplayName = "A pass starts among its own namespace's lanes, however far another namespace's lane ids reach")]
    public async Task A_pass_starts_among_its_own_namespaces_lanes()
    {
        var ct = TestContext.Current.CancellationToken;
        // One lane more than a pass visits, every one stranded, so no lane's place among the ids matters.
        const int Lanes = 1001;
        var followers = await StrandAsync("own", Lanes, ct);
        // Another namespace's lane, far below in id. A start drawn over every namespace's ids would fall below this
        // namespace's lanes at all but one pass in many millions, and the walk from there reads the same thousand each
        // time, never the one past them.
        var far = await new ActaTestSeeder(Db).SeedJobNamespaceAsync(Unique("far"), "test", ct);
        var insert = "INSERT INTO {schema}.lanes (lane_id, namespace_id, lane_name) VALUES (@p_lane_id, @p_namespace_id, 'far')";
        await Db.ExecuteRawAsync(
            Db.Provider == DbProvider.SqlServer
                ? $"SET IDENTITY_INSERT {{schema}}.lanes ON; {insert}; SET IDENTITY_INSERT {{schema}}.lanes OFF;"
                : insert,
            ct,
            ("@p_lane_id", -1_000_000_000_000 - followers[0]),
            ("@p_namespace_id", far)
        );

        // A pass repairs at most a hundred lanes, so ten leave one or more. A pass's walk of a thousand leaves a lane
        // out only when its start falls past that lane's id and no further than the next lane's, or, for the highest
        // lane, on the lowest id.
        var ready = 0;
        for (var pass = 0; pass < 60 && ready < Lanes; pass++)
        {
            await PassAsync(ct);
            ready = await CountReadyAsync(followers, ct);
        }

        Assert.Equal(Lanes, ready);
    }

    // Lanes of two members each, every head hand-set to Succeeded, so every lane is stranded behind a Blocked follower.
    // Answers the followers.
    private async Task<List<long>> StrandAsync(string prefix, int lanes, CancellationToken ct)
    {
        var enqueued = new List<EnqueueJobResponse>();
        // Each chunk holds whole lanes, head before follower.
        foreach (
            var chunk in Enumerable
                .Range(0, lanes)
                .SelectMany(i => new[] { Step($"{prefix}-{i}", "head"), Step($"{prefix}-{i}", "follower") })
                .Chunk(1000)
        )
        {
            enqueued.AddRange((await Jobs.EnqueueJobsAsync(chunk, ct)).Jobs);
        }
        await JobStateStaging.UpdateAsync(
            Db,
            enqueued.Where((_, i) => i % 2 == 0).Select(head => head.JobId),
            "job_status_code = 100 /* JobStatus.Succeeded */",
            ct
        );
        return [.. enqueued.Where((_, i) => i % 2 == 1).Select(follower => follower.JobId)];
    }

    // The followers are counted by key, a hundred a statement.
    private async Task<int> CountReadyAsync(IEnumerable<long> followers, CancellationToken ct)
    {
        var ready = 0;
        foreach (var chunk in followers.Chunk(100))
        {
            List<long> ids = [.. chunk];
            ready += await Db.From<JobStateEntity>().Where(r => ids.Contains(r.Id) && r.Status == JobStatus.Ready).CountAsync(ct);
        }
        return ready;
    }

    private Task PassAsync(CancellationToken ct) =>
        Services
            .GetRequiredService<RecoveryPass>()
            .RunAsync(Runtime.RegisteredNamespaceIds[TestNamespace], TestNamespace, releasedWorkerIds: null, ct);

    private EnqueueJobRequest Step(string lane, string label) =>
        new(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, label)), Lane: lane);

    private async Task AssertUntouchedAsync(EnqueueJobResponse follower, CancellationToken ct)
    {
        Assert.Equal(JobStatus.Blocked, await StatusAsync(follower, ct));
        Assert.Equal(0, await CountReasonAsync(follower.JobId, EventReason.LaneRepaired, ct));
    }

    // A hand UPDATE, the way an operator or a bug strands a lane: no settle runs, so nothing promotes.
    private Task SetStatusAsync(EnqueueJobResponse job, JobStatus status, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            $"UPDATE {{schema}}.jobs_state SET job_status_code = {(int)status} WHERE job_id = @p_id",
            ct,
            ("@p_id", job.JobId)
        );

    private async Task<EnqueueJobResponse> StepAsync(string lane, string label, CancellationToken ct) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, label)), Lane: lane),
            ct
        );

    private async Task<JobStatus> StatusAsync(EnqueueJobResponse outcome, CancellationToken ct) =>
        (await ReadJobAsync(outcome.JobId, ct)).Status;
}
