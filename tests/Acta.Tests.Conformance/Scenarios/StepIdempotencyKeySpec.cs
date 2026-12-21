using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the step's idempotency key: it is made from the job and the step's name alone, so every pass
/// through a step sends the provider the key the first pass sent, whatever happened to the job or to the step's row
/// in between. The step list reads back the key a body was handed. A permanent job that resets and keeps one step name
/// therefore sends one key at every firing, and one that names the step by its firing sends each firing its own.
/// </summary>
[ConformanceSpec(
    "steps.idempotency-key",
    "A step's idempotency key never changes",
    Area = "Steps",
    Contract = "A step's idempotency key is made from its job and its name alone, so no retry, crash, reclaim, restart, firing, reset or deploy changes it."
)]
[Deploys("job-step-key", "job-step-key-at-most-once", "job-step-key-period", "job-step-key-reset", "job-step-key-firing")]
public sealed class StepIdempotencyKeySpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepIdempotencyKeySpec>>
{
    [Fact(DisplayName = "A body that failed after its effect is retried under the key it was first handed")]
    public async Task A_retry_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true), ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "Two jobs that run one step name are handed two keys")]
    public async Task Two_jobs_differ()
    {
        var ct = TestContext.Current.CancellationToken;
        var one = await EnqueueAsync(new StepKeyPlan(), ct);
        var other = await EnqueueAsync(new StepKeyPlan(), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(one, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(other, ct));

        var key = Assert.Single(JobStepKeyProbes.BodyKeys[one.JobId]);
        Assert.NotEqual(key, Assert.Single(JobStepKeyProbes.BodyKeys[other.JobId]));
        Assert.Equal(key, await ReadKeyAsync(one.JobId, "charge", ct));
    }

    [Theory(DisplayName = "A step a retry runs with a stored start, or at most once, keeps the key its first try was handed")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_step_that_gains_a_stored_start_between_tries_keeps_the_key(bool recordStartLater, bool atMostOnceLater)
    {
        var ct = TestContext.Current.CancellationToken;
        var plan = new StepKeyPlan(ThrowOnce: true, RecordStartLater: recordStartLater, AtMostOnceLater: atMostOnceLater);
        var enqueued = await EnqueueAsync(plan, ct);

        // The first try runs an ordinary step, which stores nothing before its body; the retry stores the step's start.
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
        Assert.Equal(2L, (await ReadStepAsync(enqueued.JobId, "charge", ct)).StartedExecutionNumber);
    }

    [Fact(DisplayName = "Two discriminators give a step two keys of their own, and each holds across a retry")]
    public async Task Two_discriminators_differ()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true), ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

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

        Assert.Equal(RunOnceStatus.Succeeded, await run);
        Assert.True((await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber > lost, "the step was recorded by a later execution");
        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "A step whose attempt the recovery pass reclaims runs again under the same key")]
    public async Task A_reclaim_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(), ct);
        var (entered, release) = JobStepKeyProbes.HoldNextBody(enqueued.JobId);

        var run = Runtime.RunOnceAsync(enqueued, ct);
        await entered.WaitAsync(SpecWaits.Gate, ct);
        await ExpireAndReclaimAsync(enqueued.JobId, ct);
        release();

        Assert.Equal(RunOnceStatus.Succeeded, await run);
        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "A restart of a job that failed inside its step runs the step under the same key")]
    public async Task A_restart_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(FailForGood: true), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "provider answered", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "A per-period step a firing began and a later firing finishes keeps one key")]
    public async Task A_later_firing_keeps_the_key_of_the_step_it_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "job-step-key-period", ct);

        await FireAsync("job-step-key-period", slot, ct);
        await FireAsync("job-step-key-period", slot, ct);

        await AssertOneKeyAsync(slot, JobStepKeyProbes.PeriodStep, ct);
    }

    // What a job that resets gives up: under one step name, every firing sends the provider the key of the first.
    [Fact(DisplayName = "A permanent job that resets its state and keeps one step name sends the same key at every firing")]
    public async Task A_reset_before_the_next_firing_keeps_the_key_of_a_step_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "job-step-key-reset", ct);

        await FireAsync("job-step-key-reset", slot, ct);
        await FireAsync("job-step-key-reset", slot, ct);

        var (first, next) = Two(JobStepKeyProbes.BodyKeys[slot]);
        Assert.Equal(first, next);
    }

    [Fact(
        DisplayName = "A step named by its firing keeps its key when the attempt is lost after its reset, and the next firing's step has a key of its own"
    )]
    public async Task A_step_named_by_its_firing_keeps_its_key_when_the_attempt_is_lost_after_the_reset()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "job-step-key-firing", ct);
        var (reset, release) = JobStepKeyProbes.HoldAfterReset(slot);
        await TriggerAsync("job-step-key-firing", ct);

        // The reset has committed and the attempt is lost before its completion: recovery hands the firing to a new
        // execution, which finds no step row and runs the step again.
        var run = Runtime.RunOnceAsync(slot, ct);
        await reset.WaitAsync(SpecWaits.Gate, ct);
        await ExpireAndReclaimAsync(slot, ct);
        release();
        Assert.Equal(RunOnceStatus.Succeeded, await run);

        var (first, again) = Two(JobStepKeyProbes.BodyKeys[slot]);
        Assert.Equal(first, again);

        await FireAsync("job-step-key-firing", slot, ct);

        Assert.NotEqual(first, JobStepKeyProbes.BodyKeys[slot].Last());
        Assert.Equal(3, JobStepKeyProbes.BodyKeys[slot].Count);
    }

    [Fact(DisplayName = "A failed at-most-once step that a restart removes runs again under the same key")]
    public async Task A_restarted_at_most_once_failure_keeps_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key-at-most-once", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "card replaced", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "A reset followed by the same step inside one execution runs the step under the same key")]
    public async Task A_reset_and_the_step_in_one_execution_keep_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ResetThenAgain: true), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    [Fact(DisplayName = "A try that resets its state and fails is run again under the same key")]
    public async Task A_try_that_resets_and_fails_is_run_again_under_the_same_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(new StepKeyPlan(ThrowOnce: true, ResetFirst: true), ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        await AssertOneKeyAsync(enqueued.JobId, "charge", ct);
    }

    private Task<JobHandle> EnqueueAsync(StepKeyPlan plan, CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key", JobPayload.Json(plan)), ct);

    private async Task TriggerAsync(string jobName, CancellationToken ct)
    {
        var lookup = new ScheduleLookup(TestNamespace, jobName, "daily");
        Assert.Equal(ControlAction.Applied, (await Jobs.Schedules.TriggerAsync(lookup, ct: ct)).Action);
    }

    // A manual firing of the permanent job, run to its end: the job is Idle again for the next one.
    private async Task FireAsync(string jobName, long slot, CancellationToken ct)
    {
        await TriggerAsync(jobName, ct);
        await Runtime.RunOnceAsync(slot, ct);
        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slot, ct)).Status);
    }

    // The attempt's lease runs out and the recovery pass hands the job to a new execution.
    private async Task ExpireAndReclaimAsync(long jobId, CancellationToken ct)
    {
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, jobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct));
    }

    // Two bodies of the job's step ran, both under one key, and the step list reads that key back.
    private async Task AssertOneKeyAsync(long jobId, string step, CancellationToken ct)
    {
        var (first, again) = Two(JobStepKeyProbes.BodyKeys[jobId]);
        Assert.Equal(first, again);
        Assert.Equal(first, await ReadKeyAsync(jobId, step, ct));
    }

    private static (T First, T Second) Two<T>(IEnumerable<T> items)
    {
        var list = items.ToList();
        Assert.Equal(2, list.Count);
        return (list[0], list[1]);
    }

    private async Task<string> ReadKeyAsync(long jobId, string step, CancellationToken ct) =>
        (await ReadStepAsync(jobId, step, ct)).IdempotencyKey;

    private async Task<ListJobStepsItem> ReadStepAsync(long jobId, string step, CancellationToken ct) =>
        Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(JobLookup.ById(jobId)), ct)).Items, s => s.Name == step);
}
