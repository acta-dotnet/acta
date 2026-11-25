using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the step's idempotency key: a body and its check are handed one key for as long as the step's row
/// stands, so every pass through a started step sends the provider the key the first pass sent, and a row that is new in
/// a later execution carries a new key. The step list reads back the key the last pass was handed. Two limits under
/// <c>ResetStateAsync</c> are pinned as they are: a reset and the same step in one execution keep one key, and an attempt
/// killed after its reset runs again under a new key.
/// </summary>
[ConformanceSpec(
    "steps.idempotency-key",
    "A step's idempotency key holds for as long as the step's row",
    Area = "Steps",
    Contract = "A step keeps one idempotency key across a retry, a crash, a reclaim, a restart and a later firing, and a row new in a later execution has a new one."
)]
[Deploys("job-step-key", "job-step-key-at-most-once", "job-step-key-check", "job-step-key-period", "job-step-key-reset")]
public sealed class StepIdempotencyKeySpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepIdempotencyKeySpec>>
{
    [Fact(DisplayName = "A body that failed after its effect is retried under the key it was first handed")]
    public async Task A_retry_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, retry) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(first, retry);
        Assert.Equal(first, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "Two discriminators give a step two keys of their own, and each holds across a retry")]
    public async Task Two_discriminators_differ()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, retry) = Two(JobStepKeyProbes.DiscriminatedKeys[enqueued.JobId]);
        Assert.Equal(first, retry);
        Assert.NotEqual(first.Capture, first.Refund);
        var key = await ReadKeyAsync(enqueued.JobId, "charge", ct);
        Assert.DoesNotContain(key, new[] { first.Capture, first.Refund });
    }

    [Fact(DisplayName = "An attempt lost after its body ran and before the step was recorded is run again under the same key")]
    public async Task A_crash_and_its_retry_keep_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(), ct);
        var (entered, release) = JobStepKeyProbes.HoldNextBody(enqueued.JobId);

        // The job moves off the attempt while its body holds, as a crash leaves it: the step's record is refused by the
        // fence, and the run-once drive claims the job again.
        var run = Runtime.RunOnceAsync(enqueued, ct);
        await entered.WaitAsync(SpecWaits.Gate, ct);
        var lost = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        await ChaosSpecHelpers.SetReadyAsync(Db, enqueued.JobId, ct);
        release();

        Assert.Equal(RunOnceStatus.Completed, await run);
        Assert.True((await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber > lost, "the step was recorded by a later execution");
        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(first, again);
        Assert.Equal(first, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "A step whose attempt the recovery pass reclaims runs again under the same key")]
    public async Task A_reclaim_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(), ct);
        var (entered, release) = JobStepKeyProbes.HoldNextBody(enqueued.JobId);

        var run = Runtime.RunOnceAsync(enqueued, ct);
        await entered.WaitAsync(SpecWaits.Gate, ct);
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        Assert.Equal(
            1,
            (await RecoverySweep.ReclaimAtLeastOneAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct)).Reclaimed
        );
        release();

        Assert.Equal(RunOnceStatus.Completed, await run);
        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(first, again);
        Assert.Equal(first, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "A restart of a job that failed with its step started runs the step under the same key")]
    public async Task A_restart_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(FailForGood: true), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "provider answered", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(first, again);
        Assert.Equal(first, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "A per-period step a firing began and a later firing finishes keeps one key")]
    public async Task A_later_firing_keeps_the_key_of_the_step_it_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "job-step-key-period", ct);

        await FireAsync("job-step-key-period", slot, ct);
        await FireAsync("job-step-key-period", slot, ct);

        var (first, later) = Two(JobStepKeyProbes.BodyKeys[slot]);
        Assert.Equal(first, later);
        Assert.Equal(first, await ReadKeyAsync(slot, JobStepKeyProbes.PeriodStep, ct));
    }

    [Fact(DisplayName = "A step a firing reset is a new row under a new key when the next firing runs it")]
    public async Task A_reset_before_the_next_firing_gives_a_new_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "job-step-key-reset", ct);

        await FireAsync("job-step-key-reset", slot, ct);
        await FireAsync("job-step-key-reset", slot, ct);

        var (first, next) = Two(JobStepKeyProbes.BodyKeys[slot]);
        Assert.NotEqual(first, next);
    }

    [Fact(DisplayName = "A failed at-most-once step that a restart removes runs again under a new key")]
    public async Task A_restarted_at_most_once_failure_gives_a_new_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key-at-most-once", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "card replaced", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.NotEqual(first, again);
        Assert.Equal(again, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "A check is handed the key its body was handed")]
    public async Task The_check_is_handed_its_body_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key-check", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var body = Assert.Single(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(body, Assert.Single(JobStepKeyProbes.CheckKeys[enqueued.JobId]));
        Assert.Equal(body, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    // The documented limit: the row the reset removed is started again by the same execution, so the key is the same.
    [Fact(DisplayName = "A reset followed by the same step inside one execution keeps the key")]
    public async Task A_reset_and_the_step_in_one_execution_keep_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ResetThenAgain: true), ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.Equal(first, again);
    }

    // The documented limit: the retry's reset removes the row the lost attempt started, so a provider that took the first
    // call sees the second under a new key.
    [Fact(DisplayName = "An attempt lost after its reset runs again under a new key")]
    public async Task An_attempt_lost_after_its_reset_runs_again_under_a_new_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true, ResetFirst: true), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var (first, again) = Two(JobStepKeyProbes.BodyKeys[enqueued.JobId]);
        Assert.NotEqual(first, again);
        Assert.Equal(again, await ReadKeyAsync(enqueued.JobId, "charge", ct));
    }

    private Task<EnqueueJobResponse> EnqueueAsync(StepKeyPlan plan, CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key", JobPayload.Json(plan)), ct);

    // A manual firing of the permanent job, run to its end: the job is Idle again for the next one.
    private async Task FireAsync(string jobName, long slot, CancellationToken ct)
    {
        var lookup = new ScheduleLookup(TestNamespace, jobName, "daily");
        Assert.Equal(ControlAction.Applied, (await Operations.Schedules.TriggerAsync(lookup, ct: ct)).Action);
        await Runtime.RunOnceAsync(slot, ct);
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slot, ct)).Status);
    }

    private static (T First, T Second) Two<T>(IEnumerable<T> items)
    {
        var list = items.ToList();
        Assert.Equal(2, list.Count);
        return (list[0], list[1]);
    }

    private async Task<string> ReadKeyAsync(long jobId, string step, CancellationToken ct) =>
        Assert
            .Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(JobLookup.ById(jobId)), ct)).Items, s => s.Name == step)
            .IdempotencyKey;
}
