using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance for restart's status guard: Failed and Cancelled revive with a clean failure count and no stored result,
/// Executing is rejected.
/// </summary>
[ConformanceSpec(
    "restart-job.state-guard",
    "Restart revives Failed or Cancelled jobs and rejects an executing one",
    Area = "Control",
    Contract = "Restart revives a Failed or Cancelled job with failure_count reset, retention and the stored result cleared, and is Rejected from Executing."
)]
[Deploys("add-numbers")]
public sealed class RestartJobSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RestartJobSpec>>
{
    // The database clock, which is the one the verbs stamp their instants from.
    private async Task<DateTime> NowAsync(CancellationToken ct) => await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);

    private async Task<long> EnqueueAsync(CancellationToken ct)
    {
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        return enqueued.JobId;
    }

    private static JobControlInput ControlInput(string message) => new("test", null, message);

    private static Task SetJobStatusAsync(IDbSession db, long jobId, byte statusCode, CancellationToken ct) =>
        JobStateStaging.SetStatusAsync(db, jobId, statusCode, ct);

    private static Task SetFailureCountAsync(IDbSession db, long jobId, short count, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET failure_count = @p_count WHERE job_id = @p_id",
            ct,
            ("@p_count", count),
            ("@p_id", jobId)
        );

    [Fact(DisplayName = "Restart revives Failed and Cancelled jobs resetting failure_count to 0 and clearing retention")]
    public async Task Restart_revives_Failed_and_Cancelled_resetting_failure_count_and_retention()
    {
        var ct = TestContext.Current.CancellationToken;
        var input = ControlInput("revive from terminal");

        var failedJob = await EnqueueAsync(ct);
        var cancelledJob = await EnqueueAsync(ct);

        await SetJobStatusAsync(Db, failedJob, (byte)JobStatusCode.Failed, ct);
        await SetFailureCountAsync(Db, failedJob, 3, ct);
        await SetJobStatusAsync(Db, cancelledJob, (byte)JobStatusCode.Cancelled, ct);

        var outcomeFromFailed = await Services.GetRequiredService<RestartJobHandler>().RestartAsync(failedJob, input, null, ct);
        var outcomeFromCancelled = await Services.GetRequiredService<RestartJobHandler>().RestartAsync(cancelledJob, input, null, ct);

        Assert.Equal(ControlAction.Applied, outcomeFromFailed.Action);
        Assert.Equal(JobStatusCode.Ready, outcomeFromFailed.Status);
        Assert.Equal(ControlAction.Applied, outcomeFromCancelled.Action);
        Assert.Equal(JobStatusCode.Ready, outcomeFromCancelled.Status);

        var failedState = await ReadJobAsync(failedJob, ct);
        Assert.Equal(JobStatusCode.Ready, failedState.Status);
        Assert.Equal(0, failedState.FailureCount);
        Assert.Null(failedState.RetentionUntilUtc);

        var cancelledState = await ReadJobAsync(cancelledJob, ct);
        Assert.Equal(JobStatusCode.Ready, cancelledState.Status);
        Assert.Equal(0, cancelledState.FailureCount);
        Assert.Null(cancelledState.RetentionUntilUtc);
    }

    [Fact(DisplayName = "Restart passes over details that are not JSON on the event that ended the job")]
    public async Task Restart_passes_over_details_of_another_format()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        await Services.GetRequiredService<CancelJobHandler>().CancelAsync(job, ControlInput("stop"), fence: null, walkRootJobId: null, ct);
        await Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == job && e.EventCode == EventCode.JobCancelled)
            .UpdateOnlyAsync(() => new EventEntity { DetailsFormatId = JobPayloadFormat.Bytes.Id, Details = new byte[] { 0xff } }, ct);

        var outcome = await Services.GetRequiredService<RestartJobHandler>().RestartAsync(job, ControlInput("again"), null, ct);

        Assert.Equal(ControlAction.Applied, outcome.Action);
    }

    [Fact(DisplayName = "Restart clears the stored result, and the next success stores its own")]
    public async Task Restart_clears_the_stored_result_until_the_next_success()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(5, (await Jobs.GetResultAsync<AddNumbersResult>(enqueued, ct)).Sum);

        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.UpdateInputAsync(enqueued, JobPayload.Json(new AddNumbers(10, 20)), ct: ct)).Action
        );
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, ct: ct)).Action);
        Assert.Null(await Jobs.GetResultAsync(enqueued, ct));

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(30, (await Jobs.GetResultAsync<AddNumbersResult>(enqueued, ct)).Sum);
    }

    [Fact(DisplayName = "Restart from Executing is Rejected and leaves the status unchanged")]
    public async Task Restart_from_Executing_is_Rejected_and_leaves_status_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var input = ControlInput("restart while executing");

        var jobId = await EnqueueAsync(ct);
        await SetJobStatusAsync(Db, jobId, (byte)JobStatusCode.Executing, ct);

        var outcome = await Services.GetRequiredService<RestartJobHandler>().RestartAsync(jobId, input, null, ct);

        Assert.Equal(ControlAction.Rejected, outcome.Action);
        Assert.Equal(JobStatusCode.Executing, outcome.Status);

        var state = await ReadJobAsync(jobId, ct);
        Assert.Equal(JobStatusCode.Executing, state.Status);
    }
}
