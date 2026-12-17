using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the execution numbers a step row keeps. An ordinary step has no start: its row is written once, by
/// the execution that recorded its success, with no <c>started_execution_number</c>. The row of an at-most-once step,
/// and of a step whose call stores its start, is inserted by its start: <c>started_execution_number</c> names that execution and never changes, and
/// <c>recorded_execution_number</c> names the execution whose statement moved the row out of Pending, null while it is
/// Pending. The runtime facts compare against the job's execution number as the database holds it.
/// </summary>
[ConformanceSpec(
    "steps.execution-numbers",
    "A step row names the executions that recorded and, at most once, started it",
    Area = "Steps",
    Contract = "An ordinary step's row names only the execution that recorded it, an at-most-once step's row the one that started it and, once ended, the one that ended it."
)]
[Deploys("add-numbers", "job-step-basic", "job-step-fail", "job-step-key", "job-step-unserializable-result")]
public sealed class StepExecutionNumbersSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepExecutionNumbersSpec>>
{
    private const string StepName = "charge";

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "An ordinary step an attempt lost is recorded by the later execution, and a replay reads no started one")]
    public async Task Ordinary_step_recorded_after_a_crash()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueStagedJobAsync(ct);

        // Execution 1 is lost before its record, so it leaves no row; the next claim is execution 2.
        var second = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 2);
        var done = await Execution.RecordJobStepAsync(
            new RecordJobStepCommand(second, StepName, true, 0, null, null, ExpectedVersion: null),
            ct
        );

        Assert.Equal(RecordJobStepOutcomeCode.Succeeded, done.Outcome);
        Assert.Equal(((long?)null, (long?)2), await NumbersAsync(jobId, StepName, ct));

        var third = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 3);
        var replay = await Execution.StartJobStepAsync(third, StepName, atMostOnce: false, ct);
        Assert.Equal((StartJobStepOutcomeCode.ReplaySuccess, (long?)null), (replay.Outcome, replay.StartedExecutionNumber));
    }

    [Fact(DisplayName = "A step that succeeds is one row its execution recorded, and the step list reads no started execution")]
    public async Task Success_in_one_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-basic", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var step = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Succeeded, step.Status);
        Assert.Equal(((long?)null, (long?)execution), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "A step whose body threw leaves no row, and the retry that runs it again records it")]
    public async Task Retry_records_the_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueChargeAsync(new StepKeyPlan(ThrowOnce: true), ct);

        // The body throws, so the attempt fails with nothing recorded.
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        var failed = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        var recorded = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(recorded > failed, "the retry ran under a later execution");
        var step = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Succeeded, step.Status);
        Assert.Equal(((long?)null, (long?)recorded), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "A step that stores its start lists pending while its body runs, and succeeded once it is recorded")]
    public async Task Stored_start_lists_pending_while_the_body_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueChargeAsync(new StepKeyPlan(RecordStart: true), ct);
        var (entered, release) = JobStepKeyProbes.HoldNextBody(enqueued.JobId);

        var run = Runtime.RunOnceAsync(enqueued, ct);
        await entered.WaitAsync(SpecWaits.Gate, ct);

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var running = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Pending, running.Status);
        Assert.Equal(((long?)execution, (long?)null), (running.StartedExecutionNumber, running.RecordedExecutionNumber));
        Assert.Equal(Assert.Single(JobStepKeyProbes.BodyKeys[enqueued.JobId]), running.IdempotencyKey);

        release();
        Assert.Equal(RunOnceStatus.Succeeded, await run);

        var done = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Succeeded, done.Status);
        Assert.Equal(((long?)execution, (long?)execution), (done.StartedExecutionNumber, done.RecordedExecutionNumber));
        Assert.Equal((running.CreatedAtUtc, running.IdempotencyKey), (done.CreatedAtUtc, done.IdempotencyKey));
    }

    [Fact(DisplayName = "A step that stores its start and whose body threw stays pending, and the retry runs it again under the same key")]
    public async Task Stored_start_runs_again_on_the_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueChargeAsync(new StepKeyPlan(ThrowOnce: true, RecordStart: true), ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        var started = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var left = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Pending, left.Status);
        Assert.Equal(((long?)started, (long?)null), (left.StartedExecutionNumber, left.RecordedExecutionNumber));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        var recorded = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(recorded > started, "the retry ran under a later execution");
        var step = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatus.Succeeded, step.Status);
        Assert.Equal(((long?)started, (long?)recorded), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
        var keys = JobStepKeyProbes.BodyKeys[enqueued.JobId].ToArray();
        Assert.Equal([step.IdempotencyKey, step.IdempotencyKey], keys);
    }

    [Fact(DisplayName = "An at-most-once step whose body fails is recorded Failed by the execution that started it")]
    public async Task At_most_once_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-fail", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var step = Assert.Single(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Equal(((long?)execution, (long?)execution), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "An at-most-once step re-entered is interrupted by the later execution, which reads the started one back")]
    public async Task At_most_once_re_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueStagedJobAsync(ct);
        var first = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 1);
        Assert.Equal(StartJobStepOutcomeCode.Invoke, (await Execution.StartJobStepAsync(first, StepName, atMostOnce: true, ct)).Outcome);

        var second = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 2);
        var reentered = await Execution.StartJobStepAsync(second, StepName, atMostOnce: true, ct);

        Assert.Equal((StartJobStepOutcomeCode.Interrupted, (long?)1), (reentered.Outcome, reentered.StartedExecutionNumber));
        Assert.Equal(((long?)1, (long?)2), await NumbersAsync(jobId, StepName, ct));

        // Interrupted is terminal: a third entry answers the same and records nothing new.
        var third = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 3);
        Assert.Equal(1, (await Execution.StartJobStepAsync(third, StepName, atMostOnce: true, ct)).StartedExecutionNumber);
        Assert.Equal(((long?)1, (long?)2), await NumbersAsync(jobId, StepName, ct));
    }

    [Fact(DisplayName = "A step whose result cannot be recorded leaves no row")]
    public async Task Result_that_cannot_be_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-unserializable-result", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "A restart removes a failed at-most-once step, and the next execution starts a new row under its own number")]
    public async Task Restart_starts_a_failed_step_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-fail", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var before = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "try again", ct: ct)).Action);
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var after = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(after > before, "the restarted job ran under a later execution");
        var step = Assert.Single(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal(((long?)after, (long?)after), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "A step run again after a reset is a new row, recorded by the execution that ran it again")]
    public async Task Reset_then_the_step_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueChargeAsync(new StepKeyPlan(ResetThenAgain: true), ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.Equal(((long?)null, (long?)execution), await NumbersAsync(enqueued.JobId, "charge", ct));
    }

    private Task<JobHandle> EnqueueChargeAsync(StepKeyPlan plan, CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-key", JobPayload.Json(plan)), ct);

    private async Task<long> EnqueueStagedJobAsync(CancellationToken ct) =>
        (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct)).JobId;

    private async Task<IReadOnlyList<StepEntity>> ReadStepsAsync(long jobId, CancellationToken ct) =>
        await Db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);

    private async Task<(long? Started, long? Recorded)> NumbersAsync(long jobId, string name, CancellationToken ct)
    {
        var step = Assert.Single(await Db.From<StepEntity>().Where(s => s.JobId == jobId && s.StepName == name).ToListAsync(ct));
        return (step.StartedExecutionNumber, step.RecordedExecutionNumber);
    }
}
