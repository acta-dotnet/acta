using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for a step its handler calls again in the same attempt, after the call failed at its record or after
/// it returned: what the database stored decides whether the body runs a second time.
/// </summary>
[ConformanceSpec(
    "steps.called-again",
    "A step called again in the same attempt follows what was stored",
    Area = "Steps",
    Contract = "A step called again in the same attempt returns a stored result without running its body, and runs the body again when nothing was stored."
)]
[Deploys("job-step-transaction", "job-step-called-again")]
public sealed class StepCalledAgainSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepCalledAgainSpec>>
{
    private const string ProbeTable = "acta_txn_stepagain";

    private StoreFaultPlan _faults = null!;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        _faults = services.AddStoreFaultInjection();
    }

    [Fact(
        DisplayName = "A record that landed and lost its answer is not repeated: the second call returns the stored result, and the body ran once"
    )]
    public async Task Record_that_landed_is_not_repeated()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-called-again", JobPayload.None), ct);
        _faults.LoseStepRecordAnswerOnce();

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(JobStepProbes.CalledAgain, await Jobs.GetResultAsync<string>(enqueued, ct));
        Assert.Equal(1, JobStepProbes.BodyInvocations[enqueued.JobId]);
        var step = await StepOfAsync(enqueued.JobId, ct);
        Assert.Equal((StepStatus.Succeeded, null), (step.Status, step.StartedExecutionNumber));
        Assert.NotNull(step.Result);
    }

    [Fact(
        DisplayName = "A record that left no row is made again: the second call stores the step's start, runs the body and records its result"
    )]
    public async Task Record_that_left_no_row_is_made_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-called-again", JobPayload.None), ct);
        _faults.FailStepRecordOnce();

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(JobStepProbes.CalledAgain, await Jobs.GetResultAsync<string>(enqueued, ct));
        Assert.Equal(2, JobStepProbes.BodyInvocations[enqueued.JobId]);
        var step = await StepOfAsync(enqueued.JobId, ct);
        Assert.Equal(StepStatus.Succeeded, step.Status);
        Assert.Equal(step.RecordedExecutionNumber, step.StartedExecutionNumber);
        Assert.NotNull(step.Result);
    }

    [Fact(
        DisplayName = "A step whose record failed on its transaction stored nothing: the second call asks no start, and the step is one write"
    )]
    public async Task Step_whose_record_failed_stays_one_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueWriteAsync(StepTransactionProbes.CallAgain, ct);
        _faults.FailStepRecordOnce();

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(2, StepTransactionProbes.KeysOf(enqueued.JobId).Count);
        var step = await StepOfAsync(enqueued.JobId, ct);
        Assert.Equal((StepStatus.Succeeded, null), (step.Status, step.StartedExecutionNumber));
    }

    [Fact(DisplayName = "A step that committed is not repeated: called a second time, it returns the stored result, and the body ran once")]
    public async Task Step_that_committed_is_not_repeated()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueWriteAsync(StepTransactionProbes.Twice, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
        Assert.Equal(StepStatus.Succeeded, (await StepOfAsync(enqueued.JobId, ct)).Status);
    }

    private async Task<EnqueueJobResponse> EnqueueWriteAsync(string then, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        var table = await Fixture.EnsureBusinessProbeTableAsync(connection, Schema.SchemaName, ProbeTable);
        var run = new StepTransactionRun(table, Unique("marker"), then);
        return await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct);
    }

    private async Task<StepEntity> StepOfAsync(long jobId, CancellationToken ct) =>
        Assert.Single(await Db.From<StepEntity>().Where(step => step.JobId == jobId).ToListAsync(ct));
}
