using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A step name names one step of the job. A call for a name whose body is still running is refused before the second
/// body, and the refusal ends the job, since a retry would replay the first call's result into the second. Two names run
/// together both run, and one name called twice in turn runs once and replays.
/// </summary>
[ConformanceSpec(
    "steps.one-name-one-step",
    "A step name called again while its body runs is refused",
    Area = "Steps",
    Contract = "A name called while its body runs is refused before the second body and fails the job, other names overlap, and a repeat in turn replays."
)]
[Deploys("job-step-pair")]
public sealed class StepNameSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepNameSpec>>
{
    [Fact(DisplayName = "A step name called again while its body runs is refused before the second body, and the job fails at once")]
    public async Task A_name_already_running_is_refused_before_its_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepPair("send", "send", Together: true), ct);

        // Not retried, with attempts left: a retry would replay the first call's result into the second.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(1, JobStepProbes.StepBodyInvocations[(enqueued.JobId, "send")]);
        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal((JobStatus.Failed, 1L), (job.Status, job.ExecutionNumber));
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));
        Assert.Contains("already running in this attempt", failed.EventMessage, StringComparison.Ordinal);
        // The first call's body had run, so its record stands.
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "Two names run together both run, and one name called twice in turn runs once and replays")]
    public async Task Other_names_overlap_and_a_repeat_in_turn_replays()
    {
        var ct = TestContext.Current.CancellationToken;
        var together = await EnqueueAsync(new StepPair("send-1", "send-2", Together: true), ct);
        var inTurn = await EnqueueAsync(new StepPair("send", "send", Together: false), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(together, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(inTurn, ct));

        Assert.Equal(1, JobStepProbes.StepBodyInvocations[(together.JobId, "send-1")]);
        Assert.Equal(1, JobStepProbes.StepBodyInvocations[(together.JobId, "send-2")]);
        Assert.Equal(2, (await ReadStepsAsync(together.JobId, ct)).Count);
        Assert.Equal(1, JobStepProbes.StepBodyInvocations[(inTurn.JobId, "send")]);
        Assert.Single(await ReadStepsAsync(inTurn.JobId, ct));
    }

    private async Task<EnqueueJobResponse> EnqueueAsync(StepPair pair, CancellationToken ct) =>
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-pair", JobPayload.Json(pair)), ct);

    private async Task<IReadOnlyList<StepEntity>> ReadStepsAsync(long jobId, CancellationToken ct) =>
        await Db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);
}
