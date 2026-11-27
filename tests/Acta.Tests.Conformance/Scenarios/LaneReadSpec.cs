using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// The read side names a job's lane and, for a Blocked member, the lane member it waits behind; the
/// jobs list filters by lane under the same case folding as the lane name itself.
/// </summary>
[ConformanceSpec(
    "lanes.read",
    "Job reads name the lane and the member a Blocked job waits behind",
    Area = "Lanes",
    Contract = "A job read carries its lane and, while Blocked, the lane's first unfinished member, and the jobs list filters by lane."
)]
[Deploys("lane-step")]
public sealed class LaneReadSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<LaneReadSpec>>
{
    [Fact(DisplayName = "A Blocked follower reads its lane and the head it waits behind")]
    public async Task Blocked_follower_reads_its_lane_and_head()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);
        var loose = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep("", "x"))), ct);

        var headRead = await Jobs.GetAsync(head, ct);
        var followerRead = await Jobs.GetAsync(follower, ct);
        var looseRead = await Jobs.GetAsync(loose, ct);

        Assert.Equal("orders", headRead!.Lane);
        Assert.Null(headRead.BlockedBehindJobRef);
        Assert.Equal("orders", followerRead!.Lane);
        Assert.Equal(JobStatusCode.Blocked, followerRead.Status);
        Assert.Equal(head.JobRef, followerRead.BlockedBehindJobRef);
        Assert.Equal(head.JobId, followerRead.BlockedBehindJobId);
        Assert.Null(looseRead!.Lane);
        Assert.Null(looseRead.BlockedBehindJobRef);
    }

    [Fact(DisplayName = "The jobs list filters by lane, folding the filter's case")]
    public async Task Jobs_list_filters_by_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);
        await StepAsync("billing", "c", ct);
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep("", "x"))), ct);

        var page = await Operations.Ledger.ListJobsAsync(new ListJobsQuery(JobNamespace: TestNamespace, Lane: "Orders"), ct);

        Assert.Equal([follower.JobRef, head.JobRef], page.Items.Select(i => i.JobRef));
        Assert.All(page.Items, i => Assert.Equal("orders", i.Lane));
    }

    // An enqueue holds its lane's row while it takes a position; a read of the lane's committed members neither
    // waits for it nor passes over the lane.
    [Fact(DisplayName = "An enqueue still open in a lane holds up no read of the lane's committed head")]
    public async Task An_open_enqueue_holds_up_no_read_of_its_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await StepAsync(lane, "a", ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var open = await connection.BeginTransactionAsync(ct);
        await Jobs.EnqueueAsync(
            open,
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, "b")), Lane: lane),
            ct
        );

        var byLane = Operations.Ledger.ListJobsAsync(new ListJobsQuery(JobNamespace: TestNamespace, Lane: lane), ct);
        var all = Operations.Ledger.ListJobsAsync(new ListJobsQuery(JobNamespace: TestNamespace), ct);
        var read = Jobs.GetAsync(head, ct);
        var viewed = ViewLaneAsync(head.JobId, ct);
        var reads = Task.WhenAll(byLane, all, read, viewed);
        var answered = await Task.WhenAny(reads, Task.Delay(SpecWaits.Gate, ct)) == reads;
        await open.RollbackAsync(ct);

        Assert.True(answered, "A read of the lane waited for the open enqueue.");
        Assert.Contains(head.JobRef, (await byLane).Items.Select(i => i.JobRef));
        Assert.Contains(head.JobRef, (await all).Items.Select(i => i.JobRef));
        Assert.Equal(lane, (await read)!.Lane, ignoreCase: true);
        Assert.Equal(lane, await viewed, ignoreCase: true);
    }

    private async Task<string?> ViewLaneAsync(long jobId, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT lane_name FROM {Db.Qualify("jobs_view")} WHERE job_id = {jobId}";
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    private async Task<EnqueueJobResponse> StepAsync(string lane, string label, CancellationToken ct) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(lane, label)), Lane: lane),
            ct
        );
}
