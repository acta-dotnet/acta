using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the execution numbers a step row keeps: <c>started_execution_number</c> names the execution that
/// inserted the row and never changes, and <c>recorded_execution_number</c> names the execution whose statement moved the
/// row out of Pending, null while it is Pending. A start answers the stored started number, also for a row that already
/// existed. The runtime facts compare against the job's execution number as the database holds it.
/// </summary>
[ConformanceSpec(
    "steps.execution-numbers",
    "A step row names the execution that started it and the one that recorded it",
    Area = "Steps",
    Contract = "A step keeps the execution that inserted it and names the one that ended it, none while Pending, and a removed row starts again under the new execution."
)]
[Deploys("add-numbers", "job-check-step", "job-step-basic", "job-step-fail", "job-step-unserializable-result")]
public sealed class StepExecutionNumbersSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepExecutionNumbersSpec>>
{
    private const string StepName = "charge";

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "An ordinary step run again after a crash keeps the execution that started it, and the later one records it")]
    public async Task Ordinary_step_rerun_after_a_crash()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueStagedJobAsync(ct);
        var first = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 1);
        var opened = await Execution.StartJobStepAsync(first, StepName, atMostOnce: false, ct);
        Assert.Equal((StartJobStepOutcomeCode.Invoke, 1L), (opened.Outcome, opened.StartedExecutionNumber));
        Assert.Equal((1L, (long?)null), await NumbersAsync(jobId, StepName, ct));

        // The attempt is lost before its record; the next claim is execution 2.
        var second = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 2);
        var again = await Execution.StartJobStepAsync(second, StepName, atMostOnce: false, ct);
        Assert.Equal((StartJobStepOutcomeCode.InvokeAgain, 1L), (again.Outcome, again.StartedExecutionNumber));
        Assert.Equal((1L, (long?)null), await NumbersAsync(jobId, StepName, ct));

        var done = await Execution.CompleteJobStepAsync(
            new CompleteJobStepCommand(second, StepName, true, 0, null, null, again.Version),
            ct
        );

        Assert.Equal(CompleteJobStepOutcomeCode.Succeeded, done.Outcome);
        Assert.Equal((1L, (long?)2), await NumbersAsync(jobId, StepName, ct));

        var third = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 3);
        var replay = await Execution.StartJobStepAsync(third, StepName, atMostOnce: false, ct);
        Assert.Equal((StartJobStepOutcomeCode.ReplaySuccess, 1L), (replay.Outcome, replay.StartedExecutionNumber));
    }

    [Fact(DisplayName = "A step that succeeds in one execution is started and recorded by it, and the step list reads both")]
    public async Task Success_in_one_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-basic", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var step = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatusCode.Succeeded, step.Status);
        Assert.Equal((execution, (long?)execution), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "A check that finds a started step's effect records it under the execution that asked")]
    public async Task Check_finds_the_step_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-check-step", JobPayload.Json(new CheckStepFault(BodyThrows: true))),
            ct
        );

        // The body has its effect and throws, so the attempt fails with the step started and unrecorded.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        var started = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.Equal((started, (long?)null), await NumbersAsync(enqueued.JobId, "charge", ct));

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var recorded = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(recorded > started, "the retry ran under a later execution");
        Assert.Equal(1, JobCheckStepProbes.CheckInvocations[enqueued.JobId]);
        var step = Assert.Single((await Jobs.ListStepsAsync(new ListJobStepsQuery(enqueued), ct)).Items);
        Assert.Equal(StepStatusCode.Succeeded, step.Status);
        Assert.Equal((started, (long?)recorded), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "An at-most-once step whose body fails is recorded Failed by the execution that started it")]
    public async Task At_most_once_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-fail", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var step = Assert.Single(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal(StepStatusCode.Failed, step.Status);
        Assert.Equal((execution, (long?)execution), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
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

        Assert.Equal((StartJobStepOutcomeCode.Interrupted, 1L), (reentered.Outcome, reentered.StartedExecutionNumber));
        Assert.Equal((1L, (long?)2), await NumbersAsync(jobId, StepName, ct));

        // Interrupted is terminal: a third entry answers the same and records nothing new.
        var third = await ExecutionFenceStaging.ExecutingAsync(Db, jobId, ct, executionNumber: 3);
        Assert.Equal(1, (await Execution.StartJobStepAsync(third, StepName, atMostOnce: true, ct)).StartedExecutionNumber);
        Assert.Equal((1L, (long?)2), await NumbersAsync(jobId, StepName, ct));
    }

    [Fact(DisplayName = "A step whose result cannot be recorded stays started by its execution and recorded by none")]
    public async Task Result_that_cannot_be_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-unserializable-result", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var execution = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        var step = Assert.Single(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal(StepStatusCode.Pending, step.Status);
        Assert.Equal((execution, (long?)null), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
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
        Assert.Equal((after, (long?)after), (step.StartedExecutionNumber, step.RecordedExecutionNumber));
    }

    [Fact(DisplayName = "A restart keeps a started step, and the execution after it records the step under the started number")]
    public async Task Restart_keeps_a_started_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-check-step", JobPayload.Json(new CheckStepFault(BodyFailsForGood: true))),
            ct
        );
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var started = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, "provider answered", ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var recorded = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(recorded > started, "the restarted job ran under a later execution");
        Assert.Equal((started, (long?)recorded), await NumbersAsync(enqueued.JobId, "charge", ct));
    }

    [Fact(DisplayName = "A step run again after a reset in a later execution is a new row started by that execution")]
    public async Task Reset_then_the_step_in_a_later_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-check-step", JobPayload.Json(new CheckStepFault(BodyThrows: true, ResetFirst: true))),
            ct
        );

        // Each attempt resets before the step: the first leaves the step started when its body throws.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        var first = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.Equal((first, (long?)null), await NumbersAsync(enqueued.JobId, "charge", ct));

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var second = (await ReadJobAsync(enqueued.JobId, ct)).ExecutionNumber;
        Assert.True(second > first, "the retry ran under a later execution");
        Assert.Equal((second, (long?)second), await NumbersAsync(enqueued.JobId, "charge", ct));
        Assert.False(JobCheckStepProbes.CheckInvocations.ContainsKey(enqueued.JobId));
    }

    private async Task<long> EnqueueStagedJobAsync(CancellationToken ct) =>
        (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct)).JobId;

    private async Task<IReadOnlyList<StepEntity>> ReadStepsAsync(long jobId, CancellationToken ct) =>
        await Db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);

    private async Task<(long Started, long? Recorded)> NumbersAsync(long jobId, string name, CancellationToken ct)
    {
        var step = Assert.Single(await Db.From<StepEntity>().Where(s => s.JobId == jobId && s.StepName == name).ToListAsync(ct));
        return (step.StartedExecutionNumber, step.RecordedExecutionNumber);
    }
}
