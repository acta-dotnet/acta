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
        Assert.Equal(JobStatus.Blocked, followerRead.Status);
        Assert.Equal(head.JobRef, followerRead.BlockedBehindJobRef);
        Assert.Equal(head.JobId, followerRead.BlockedBehindJobId);
        Assert.Null(looseRead!.Lane);
        Assert.Null(looseRead.BlockedBehindJobRef);
    }

    [Fact(DisplayName = "An explanation of a Blocked follower names the member it waits behind and that member's status")]
    public async Task Explaining_a_blocked_follower_names_the_job_ahead()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var second = await StepAsync("orders", "b", ct);
        var third = await StepAsync("orders", "c", ct);

        // The head moves the lane on for both; once it is paused, the lane's first unfinished member still does.
        Assert.Equal($"Blocked in its lane behind {head.JobRef}, which is Ready.", (await Jobs.ExplainAsync(second, ct))!.Headline);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(head, ct: ct)).Action);
        var explained = await Jobs.ExplainAsync(third, ct);

        Assert.Equal($"Blocked in its lane behind {head.JobRef}, which is Paused.", explained!.Headline);
        Assert.Contains(explained.NextActions, a => a.Description.Contains($"'jobs explain {head.JobRef}'", StringComparison.Ordinal));
        Assert.DoesNotContain("Blocked", (await Jobs.ExplainAsync(head, ct))!.Headline, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "The jobs list filters by lane, folding the filter's case")]
    public async Task Jobs_list_filters_by_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var head = await StepAsync("orders", "a", ct);
        var follower = await StepAsync("orders", "b", ct);
        await StepAsync("billing", "c", ct);
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "lane-step", JobPayload.Json(new LaneStep("", "x"))), ct);

        var page = await Jobs.ListAsync(new ListJobsQuery(JobNamespace: TestNamespace, Lane: "Orders"), ct);

        // Two jobs created in one millisecond list in either order.
        Assert.Equal([head.JobRef, follower.JobRef], page.Items.Select(i => i.JobRef).ToHashSet());
        Assert.All(page.Items, i => Assert.Equal("orders", i.Lane));
    }

    // An enqueue holds its lane's row, exclusive on SQL Server, while it takes a position; a read of the lane's committed
    // members neither waits for that lock nor passes over the lane. The lane row alone is held, as the position update
    // holds it: a new member's own uncommitted rows are another lock, which a locking read may wait for.
    [Fact(DisplayName = "A lane row held as an enqueue's position update holds it holds up no read of the lane's committed head")]
    public async Task A_held_lane_row_holds_up_no_read_of_its_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var lane = Unique("orders");
        var head = await StepAsync(lane, "a", ct);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var open = await connection.BeginTransactionAsync(ct);
        await using (var hold = connection.CreateCommand())
        {
            hold.Transaction = open;
            hold.CommandText =
                $"UPDATE {Db.Qualify("lanes")} SET last_position = last_position "
                + $"WHERE lane_id = (SELECT r.lane_id FROM {Db.Qualify("jobs_state")} r WHERE r.job_id = {head.JobId})";
            Assert.Equal(1, await hold.ExecuteNonQueryAsync(ct));
        }

        var byLane = Jobs.ListAsync(new ListJobsQuery(JobNamespace: TestNamespace, Lane: lane), ct);
        var all = Jobs.ListAsync(new ListJobsQuery(JobNamespace: TestNamespace), ct);
        var read = Jobs.GetAsync(head, ct);
        var viewed = ViewLaneAsync(head.JobId, ct);
        var reads = Task.WhenAll(byLane, all, read, viewed);
        var answered = await Task.WhenAny(reads, Task.Delay(SpecWaits.Gate, ct)) == reads;
        await open.RollbackAsync(ct);

        Assert.True(answered, "A read of the lane waited for the held lane row.");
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
