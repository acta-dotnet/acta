using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// Conformance for <c>record_job_step</c>, which records a step's outcome: a started step's under the version its start
/// returned, and a step with no start in one write, under the job's reset count.
/// </summary>
[ConformanceSpec(
    "record-job-step.decision",
    "Recording a step stores a success or fails an at-most-once step",
    Area = "Execution",
    Contract = "Stores a step's success, in one write when it has no start, or an at-most-once failure, and writes nothing on a stale version, held name or old reset count."
)]
[Deploys("add-numbers")]
public sealed class RecordJobStepSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RecordJobStepSpec>>
{
    private const string StepName = "ship";
    private const string Reason = "carrier offline";
    private static readonly byte[] Result = Encoding.UTF8.GetBytes("{\"tracking\":\"x1\"}");

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "A success stores the result and marks the step Succeeded")]
    public async Task Success_stores_the_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var start = await Execution.StartJobStepAsync(job, StepName, atMostOnce: false, ct);

        var done = await SucceedAsync(job, start.Version, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded), done);
        var step = await ReadStepAsync(job, ct);
        Assert.Equal(StepStatusCode.Succeeded, step.Status);
        Assert.Equal(JobPayloadFormat.Json.Id, step.ResultFormatId);
        Assert.Equal(Result, step.Result);
        Assert.Null(step.FailureMessage);
        Assert.Equal(start.Version + 1, step.Version);
    }

    [Fact(DisplayName = "An at-most-once body's failure ends the step Failed with its reason")]
    public async Task Failure_fails_the_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var start = await Execution.StartJobStepAsync(job, StepName, atMostOnce: true, ct);

        var failed = await FailAsync(job, start.Version, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.Failed), failed);
        var step = await ReadStepAsync(job, ct);
        Assert.Equal(StepStatusCode.Failed, step.Status);
        Assert.Equal(Reason, step.FailureMessage);
        Assert.Null(step.Result);
        Assert.Equal(start.Version + 1, step.Version);
    }

    [Fact(DisplayName = "A success or a failure carrying a stale version reports StaleVersion and writes nothing")]
    public async Task Stale_version_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var stale = await Execution.StartJobStepAsync(job, StepName, atMostOnce: false, ct);
        // A concurrent invocation of the same step records first and moves the version on.
        await SucceedAsync(job, stale.Version, ct);
        var before = await ReadStepAsync(job, ct);

        var success = await SucceedAsync(job, stale.Version, ct);
        var failure = await FailAsync(job, stale.Version, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), success);
        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), failure);
        var after = await ReadStepAsync(job, ct);
        Assert.Equal(StepStatusCode.Succeeded, after.Status);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(Result, after.Result);
        Assert.Null(after.FailureMessage);
    }

    [Fact(DisplayName = "A success with no start stores the step in one write, with no started execution")]
    public async Task One_write_stores_a_step_with_no_start()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);

        var done = await RecordAsync(job, resetCount: 0, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded), done);
        var step = await ReadStepAsync(job, ct);
        Assert.Equal(StepStatusCode.Succeeded, step.Status);
        Assert.Equal(JobPayloadFormat.Json.Id, step.ResultFormatId);
        Assert.Equal(Result, step.Result);
        Assert.Null(step.StartedExecutionNumber);
        Assert.Equal(job.ExecutionNumber, step.RecordedExecutionNumber);
        Assert.Equal(0, step.Version);
    }

    [Fact(DisplayName = "A success with no start reports StaleVersion and writes nothing when a row holds the name")]
    public async Task One_write_leaves_a_held_name_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var started = await Execution.StartJobStepAsync(job, StepName, atMostOnce: true, ct);

        var overStart = await RecordAsync(job, resetCount: 0, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), overStart);
        var pending = await ReadStepAsync(job, ct);
        Assert.Equal(StepStatusCode.Pending, pending.Status);
        Assert.Equal(started.Version, pending.Version);

        await SucceedAsync(job, started.Version, ct);
        var recorded = await ReadStepAsync(job, ct);
        var overSuccess = await RecordAsync(job, resetCount: 0, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), overSuccess);
        Assert.Equal(recorded.Version, (await ReadStepAsync(job, ct)).Version);
    }

    [Fact(DisplayName = "A success with no start is refused under a reset count the job has moved past")]
    public async Task One_write_is_refused_under_a_past_reset_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var reset = await Services.GetRequiredService<JobsOperations>().ResetJobStateAsync(job, ct);

        // The body ran under the key of the count before the reset, so its record is not this job state's.
        var stale = await RecordAsync(job, resetCount: reset.ResetCount - 1, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), stale);
        var jobId = job.JobId;
        Assert.Equal(0, await Db.From<StepEntity>().Where(s => s.JobId == jobId).CountAsync(ct));

        var current = await RecordAsync(job, reset.ResetCount, ct);

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded), current);
        Assert.Equal(StepStatusCode.Succeeded, (await ReadStepAsync(job, ct)).Status);
    }

    [Fact(DisplayName = "A started step's record is refused once a reset removed its row and the name was started again")]
    public async Task A_started_record_is_refused_under_a_past_reset_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        var first = await Execution.StartJobStepAsync(job, StepName, atMostOnce: true, ct);
        var reset = await Services.GetRequiredService<JobsOperations>().ResetJobStateAsync(job, ct);
        var second = await Execution.StartJobStepAsync(job, StepName, atMostOnce: true, ct);
        Assert.Equal(first.Version, second.Version);

        // The first body began before the reset, and its record meets the second start's row at the same version.
        var stale = await Execution.RecordJobStepAsync(
            new RecordJobStepCommand(job, StepName, true, JobPayloadFormat.Json.Id, Result, null, first.Version, reset.ResetCount - 1),
            ct
        );

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.StaleVersion), stale);
        Assert.Equal(StepStatusCode.Pending, (await ReadStepAsync(job, ct)).Status);

        var current = await Execution.RecordJobStepAsync(
            new RecordJobStepCommand(job, StepName, true, JobPayloadFormat.Json.Id, Result, null, second.Version, reset.ResetCount),
            ct
        );

        Assert.Equal(new RecordJobStepResponse(RecordJobStepOutcomeCode.Succeeded), current);
    }

    // A job staged Executing, as a claim leaves it, so the step writes pass the execution fence.
    private async Task<ExecutionFence> EnqueueAsync(CancellationToken ct) =>
        await ExecutionFenceStaging.ExecutingAsync(
            Db,
            (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct)).JobId,
            ct
        );

    private Task<RecordJobStepResponse> SucceedAsync(ExecutionFence job, long version, CancellationToken ct) =>
        Execution.RecordJobStepAsync(new RecordJobStepCommand(job, StepName, true, JobPayloadFormat.Json.Id, Result, null, version), ct);

    // The one write of a step with no start: no version, under the reset count its key was made from.
    private Task<RecordJobStepResponse> RecordAsync(ExecutionFence job, long resetCount, CancellationToken ct) =>
        Execution.RecordJobStepAsync(
            new RecordJobStepCommand(job, StepName, true, JobPayloadFormat.Json.Id, Result, null, ExpectedVersion: null, resetCount),
            ct
        );

    private Task<RecordJobStepResponse> FailAsync(ExecutionFence job, long version, CancellationToken ct) =>
        Execution.RecordJobStepAsync(
            new RecordJobStepCommand(job, StepName, Succeeded: false, ResultFormatId: 0, Result: null, Reason, version),
            ct
        );

    private async Task<StepEntity> ReadStepAsync(ExecutionFence job, CancellationToken ct)
    {
        var jobId = job.JobId;
        return Assert.Single(await Db.From<StepEntity>().Where(s => s.JobId == jobId && s.StepName == StepName).ToListAsync(ct));
    }
}
