using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Retiring a definition cancels its parked laned jobs in passes, each its own transaction, and each pass hands every lane
/// it locked to its next member by position once its own jobs are cancelled. A member of the retired definition handed on
/// that way is cancelled by a later pass, so the lanes end with the next member of another definition promoted, and the
/// passes run to the end after the caller has gone. A running head of the retired definition lands Cancelled when its
/// attempt ends and hands its lane on then. The passes here cancel two jobs each.
/// </summary>
[ConformanceSpec(
    "lanes.retire",
    "A retire cancels its laned jobs in passes and hands each lane on",
    Area = "Lanes",
    Contract = "A definition retire cancels its parked laned jobs in bounded passes that each hand their lanes on by position, and runs them all even if the caller is gone."
)]
[Deploys("chaos-holding", "lane-defined", "lane-step")]
public sealed class LaneRetireSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<LaneRetireSpec>>
{
    private readonly CancelOnFirstWake _wakeups = new();

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        // Registered ahead of UseActa's TryAddSingleton, so the retire publishes through it.
        services.AddSingleton<IWorkerWakeup>(_wakeups);
        base.ConfigureServices(services, testNamespace);
        services.PostConfigure<JobsOptions>(static options => options.RetirePassSize = 2);
    }

    [Fact(
        DisplayName = "A retire whose caller is cancelled after its first pass still runs its passes until no laned job of the definition is live"
    )]
    public async Task Retire_passes_run_to_the_end_after_the_caller_is_gone()
    {
        var ct = TestContext.Current.CancellationToken;
        var loose = await Jobs.EnqueueAsync(Step("", "loose", lane: null), ct);
        var head = await Jobs.EnqueueAsync(Step("orders", "head", "orders"), ct);
        var follower = await Jobs.EnqueueAsync(Step("orders", "follower", "orders"), ct);
        var other = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "lane-defined", JobPayload.Json(new LaneDefinedStep("other")), Lane: "orders"),
            ct
        );
        var definition = await Operations.Definitions.GetAsync(TestNamespace, "lane-step", ct);

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _wakeups.Cancel = caller;
        try
        {
            await Operations.Definitions.RetireAsync(TestNamespace, "lane-step", definition!.Version, "tester", "retired", caller.Token);
        }
        catch (OperationCanceledException)
        {
            // The caller went away after the first pass committed; what the passes leave behind is the point.
        }

        // Three jobs take two passes, and the second runs after the caller has gone.
        var settled = await SpecWaits.RepeatUntilAsync(
            () => ReadStatusesAsync([loose, head, follower, other], ct),
            static s => s is [JobStatusCode.Cancelled, JobStatusCode.Cancelled, JobStatusCode.Cancelled, JobStatusCode.Ready],
            ct
        );
        Assert.Equal([JobStatusCode.Cancelled, JobStatusCode.Cancelled, JobStatusCode.Cancelled, JobStatusCode.Ready], settled);
    }

    [Fact(DisplayName = "A retire with more parked laned jobs than one pass cancels them all before it returns and hands every lane on")]
    public async Task Retire_with_more_jobs_than_one_pass_hands_every_lane_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var looseOne = await Jobs.EnqueueAsync(Step("", "loose-one", lane: null), ct);
        var looseTwo = await Jobs.EnqueueAsync(Step("", "loose-two", lane: null), ct);
        var headA = await Jobs.EnqueueAsync(Step("a", "head-a", "a"), ct);
        var otherA = await Jobs.EnqueueAsync(Other("a"), ct);
        var headB = await Jobs.EnqueueAsync(Step("b", "head-b", "b"), ct);
        var followerB = await Jobs.EnqueueAsync(Step("b", "follower-b", "b"), ct);
        var otherB = await Jobs.EnqueueAsync(Other("b"), ct);
        var definition = await Operations.Definitions.GetAsync(TestNamespace, "lane-step", ct);

        var retired = await Operations.Definitions.RetireAsync(TestNamespace, "lane-step", definition!.Version, "tester", "retired", ct);

        Assert.Equal(ControlAction.Applied, retired.Action);
        foreach (var job in new[] { looseOne, looseTwo, headA, headB, followerB })
        {
            Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(job.JobId, ct)).Status);
        }

        // A pass that cancels a lane's head hands the lane to its next member, the retired definition's own follower in lane
        // b, which a later pass cancels and hands on again.
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(otherA.JobId, ct)).Status);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(otherB.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A running laned head of the retired definition lands Cancelled instead of retrying and hands its lane on")]
    public async Task A_running_head_of_the_retired_definition_hands_its_lane_on()
    {
        var ct = TestContext.Current.CancellationToken;
        // Held past any slow step: a timeout before the heartbeat learns of the retire would plan a retry.
        var head = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "chaos-holding", JobPayload.None, Lane: "orders"), ct);
        var follower = await Jobs.EnqueueAsync(Step("orders", "follower", "orders"), ct);
        Assert.Equal(JobStatusCode.Blocked, (await ReadJobAsync(follower.JobId, ct)).Status);
        ChaosProbes.Reset(head.JobId);

        var run = Runtime.RunOnceAsync(head, ct);
        await ChaosProbes.WaitStartedAsync(head.JobId, ct);
        var definition = await Operations.Definitions.GetAsync(TestNamespace, "chaos-holding", ct);
        await Operations.Definitions.RetireAsync(TestNamespace, "chaos-holding", definition!.Version, "retired mid-run", "tester", ct);
        await RunAnsweredHeartbeatAsync(ct);
        ChaosProbes.Fail(head.JobId);

        Assert.Equal(RunOnceStatus.Completed, await run);
        Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(head.JobId, ct)).Status);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(follower.JobId, ct)).Status);
    }

    private EnqueueJobRequest Step(string probeLane, string label, string? lane) =>
        new(TestNamespace, "lane-step", JobPayload.Json(new LaneStep(probeLane, label)), Lane: lane);

    private EnqueueJobRequest Other(string lane) =>
        new(TestNamespace, "lane-defined", JobPayload.Json(new LaneDefinedStep("other-" + lane)), Lane: lane);

    /// <summary>The in-process wakeup, cancelling the caller's token at the first publish it sees.</summary>
    private sealed class CancelOnFirstWake : IWorkerWakeup
    {
        private readonly InProcessWakeup _inner = new();

        public CancellationTokenSource? Cancel { get; set; }

        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
        {
            Cancel?.Cancel();
            return _inner.WakeAsync(channel, reason, ct);
        }

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            _inner.WaitAsync(channel, timeout, ct);
    }
}
