using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the handler-initiated control verbs (<c>ctx.FailAsync</c> / <c>CancelAsync</c> /
/// <c>PauseAsync</c>): each is a deliberate decision that finalizes the attempt through
/// <c>complete_executions</c> to a terminal/hold Status, does not return to user code, leaves the
/// failure budget untouched, writes no result, and stamps the matching reason + lifecycle event.
/// </summary>
[ConformanceSpec(
    "handler-control.terminal-decisions",
    "Handler Fail Cancel Pause finalize the attempt without returning to user code",
    Area = "Control",
    Contract = "Handler control verbs and non-retryable exceptions finalize the attempt without returning to user code, budget untouched and no result written."
)]
[Deploys(
    "job-handler-cancel",
    "job-handler-fail",
    "job-handler-pause",
    "job-reschedule-delay",
    "job-sleep-basic",
    "job-throw-not-implemented",
    "job-wait-signal",
    "missing-service-probe"
)]
public sealed class HandlerControlSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<HandlerControlSpec>>
{
    [Fact(
        DisplayName = "Handler fail lands terminal Failed with budget untouched, no result, the matching reason, and no post-control user code"
    )]
    public async Task Fail_ends_terminal_failed_without_returning_to_user_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-fail", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Failed, job.Status);
        Assert.Null(job.LeasedByWorkerId);
        Assert.Null(job.NextRunAtUtc);
        Assert.Equal(0, job.FailureCount);
        var finishedEvent = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.HandlerFailed, EventDetail(finishedEvent, "reason"));

        // Did not return to user code, and the failed attempt persisted no result payload.
        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, "ran.before", ct));
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
        Assert.Null(await Services.GetRequiredService<GetJobResultHandler>().ReadAsync(enqueued.JobId, null, ct));

        // A handler fail is the job failing for good: one job.failed event and no separate cancel/pause lifecycle event.
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobFailed, ct));
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobCancelled, ct));
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobPaused, ct));
    }

    [Fact(DisplayName = "A non-retryable exception lands terminal Failed without retries")]
    public async Task Non_retryable_exception_lands_terminal_failed_without_retries()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-throw-not-implemented", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Failed, job.Status);
        Assert.Null(job.NextRunAtUtc);
        Assert.Equal(0, job.FailureCount);
        var finishedEvent = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(finishedEvent, "reason"));
        Assert.NotNull(job.RetentionUntilUtc);

        // A single terminal failure and no failed-and-retried attempt: the attempt was never re-armed for a retry.
        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, "ran.before", ct));
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobFailed, ct));
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct));

        // A second tick on this job finds nothing: the job is terminal, not waiting on a retry.
        // Target the job id: a namespace-wide tick can legitimately claim a manifest schedule slot
        // whenever the test happens to straddle the slot's cron boundary.
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, enqueued.JobId, ct));
    }

    [Fact(
        DisplayName = "A handler DI cannot build lands terminal Failed on its first attempt, names the missing service, and raises its final-failure alert"
    )]
    public async Task Handler_di_cannot_build_lands_terminal_failed_on_its_first_attempt()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "missing-service-probe", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Failed, job.Status);
        Assert.Equal(0, job.FailureCount);
        var finishedEvent = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(finishedEvent, "reason"));
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct));

        var explained = await Jobs.ExplainAsync(enqueued, ct);
        Assert.Contains("'TestJobs.UnregisteredDependency'", explained!.Reason, StringComparison.Ordinal);

        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        await AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, namespaceId, enqueued.JobId, options: null, drain: null, ct);
        var alert = Assert.Single(await ReadAlertsAsync(namespaceId, ct), a => a.JobId == enqueued.JobId);
        Assert.Equal(AlertKindCode.FinalFailure, alert.Kind);
        Assert.Contains("'TestJobs.UnregisteredDependency'", alert.AlertMessage, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Handler cancel lands terminal Cancelled with the matching reason, no result, and a JobCancelled lifecycle event")]
    public async Task Cancel_ends_terminal_cancelled_and_emits_job_cancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-cancel", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Cancelled, job.Status);
        Assert.Null(job.LeasedByWorkerId);
        Assert.Null(job.NextRunAtUtc);
        Assert.Equal(0, job.FailureCount);
        var cancelEvent = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobCancelled, ct);
        Assert.Equal(EventReason.HandlerCancelled, EventDetail(cancelEvent, "reason"));

        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
        Assert.Null(await Services.GetRequiredService<GetJobResultHandler>().ReadAsync(enqueued.JobId, null, ct));

        var yielded = await ReadSingleEventAsync(enqueued.JobId, EventCode.JobExecutionYielded, ct);
        Assert.Equal("cancelled", EventDetail(yielded, "outcome"));
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobCancelled, ct));
    }

    [Fact(DisplayName = "Handler pause holds Paused with a next run, the matching reason, no result, and a JobPaused lifecycle event")]
    public async Task Pause_holds_paused_with_a_next_run_and_emits_job_paused()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-pause", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Paused, job.Status);
        Assert.Null(job.LeasedByWorkerId);
        // A next run is what marks the pause as held, so no schedule change can lift it.
        Assert.NotNull(job.NextRunAtUtc);
        Assert.Equal(0, job.FailureCount);
        var pauseEvent = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobPaused, ct);
        Assert.Equal(EventReason.HandlerPaused, EventDetail(pauseEvent, "reason"));

        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
        Assert.Null(await Services.GetRequiredService<GetJobResultHandler>().ReadAsync(enqueued.JobId, null, ct));

        var yielded = await ReadSingleEventAsync(enqueued.JobId, EventCode.JobExecutionYielded, ct);
        Assert.Equal("paused", EventDetail(yielded, "outcome"));
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobPaused, ct));

        // A paused Job is not claimable: a second tick on its id finds nothing and leaves it Paused.
        // Target the job id: a namespace-wide tick can legitimately claim a manifest schedule slot
        // whenever the test happens to straddle the slot's cron boundary.
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(TestNamespace, enqueued.JobId, ct));
        Assert.Equal(JobStatusCode.Paused, (await ReadJobAsync(enqueued.JobId, ct)).Status);
    }

    [Theory(DisplayName = "A park's sentence is on the job's event, and the attempt that yielded carries none")]
    [InlineData("job-reschedule-delay", EventCode.JobRescheduled, "cooldown")]
    [InlineData("job-sleep-basic", EventCode.JobSlept, "waiting")]
    [InlineData("job-wait-signal", EventCode.JobSuspended, "Signal 'go' pending.")]
    [InlineData("job-handler-pause", EventCode.JobPaused, "awaiting manual review")]
    [InlineData("job-handler-cancel", EventCode.JobCancelled, "duplicate request")]
    public async Task A_parks_sentence_is_on_the_jobs_event(string job, EventCode parked, string sentence)
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, job, JobPayload.None), ct);

        await Runtime.RunOnceAsync(enqueued, ct);

        Assert.Equal(sentence, (await ReadSingleEventAsync(enqueued.JobId, parked, ct)).EventMessage);
        Assert.Null((await ReadSingleEventAsync(enqueued.JobId, EventCode.JobExecutionYielded, ct)).EventMessage);
    }

    [Fact(DisplayName = "A handler-paused job resumes to Ready via external control")]
    public async Task Paused_job_resumes_to_ready_via_external_control()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-pause", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Paused, (await ReadJobAsync(enqueued.JobId, ct)).Status);

        var resumed = await Jobs.ResumeAsync(JobLookup.ById(enqueued.JobId), "operator resumed", ct: ct);
        Assert.Equal(ControlAction.Applied, resumed.Action);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(enqueued.JobId, ct)).Status);
    }
}
