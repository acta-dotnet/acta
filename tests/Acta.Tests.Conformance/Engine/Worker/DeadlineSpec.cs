using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// Conformance for whole-job deadlines. A Strict deadline auto-terminates an overdue job at
/// admission and refuses to re-arm a retry whose next attempt would land past the deadline, without
/// consuming the retry budget. An Advisory deadline never auto-terminates; the handler observes
/// ctx.IsOverdue and decides.
/// </summary>
[ConformanceSpec(
    "deadline.strict",
    "A Strict deadline terminates an overdue job and blocks a retry past the deadline",
    Area = "Execution",
    Contract = "A Strict deadline lands the job Cancelled with JobDeadlineExceeded at admission or when the next retry would overshoot, without consuming the retry budget."
)]
[Deploys("deadline-advisory-probe", "deadline-retry-probe", "deadline-strict-probe", "deadline-strict-wait-probe")]
public sealed class DeadlineSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<DeadlineSpec>>
{
    [Fact(DisplayName = "Strict admission cancels without running the handler")]
    public async Task Strict_overdue_at_admission_cancels_without_running_handler()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-strict-probe", JobPayload.None), ct);

        await MakeOverdueAsync(enqueued.JobId, ct);
        await Runtime.RunOnceAsync(enqueued, ct).WaitAsync(SpecWaits.Gate, ct);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatus.Cancelled, snapshot!.Status);
        Assert.Equal(0, snapshot.FailureCount);

        var events = await GetEventsByJobId.Run(Services, enqueued.JobId, ct);
        var yielded = Assert.Single(events, e => e.EventCode == EventCode.JobExecutionYielded);
        Assert.Equal("cancelled", yielded.Outcome);
        Assert.Equal(EventReason.DeadlineExceeded, yielded.Reason);

        // A read checks no fence, so any execution of the job reads its slot.
        var ran = await CheckpointAccess.GetAsync(
            Services.GetRequiredService<ExecutionOperations>(),
            new ExecutionFence(enqueued.JobId, 0, 0),
            CheckpointKind.Variable,
            "ran",
            ct
        );
        Assert.Null(ran);
    }

    [Fact(DisplayName = "Strict blocks a retry past the deadline")]
    public async Task Strict_retry_past_deadline_is_terminal_not_rearmed()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-retry-probe", JobPayload.None), ct);

        await Runtime.RunOnceAsync(enqueued, ct).WaitAsync(SpecWaits.Gate, ct);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatus.Cancelled, snapshot!.Status);
        Assert.Equal(0, snapshot.FailureCount);

        var events = await GetEventsByJobId.Run(Services, enqueued.JobId, ct);
        var yielded = Assert.Single(events, e => e.EventCode == EventCode.JobExecutionYielded);
        Assert.Equal("cancelled", yielded.Outcome);
        Assert.Equal(EventReason.DeadlineExceeded, yielded.Reason);
    }

    [Fact(DisplayName = "Strict leaves a job suspended on an unbounded wait alone and cancels it when it is next claimed")]
    public async Task Strict_does_not_end_a_suspended_job_until_it_is_claimed()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-strict-wait-probe", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        await MakeOverdueAsync(enqueued.JobId, ct);

        // A deadline is read at admission, and a job that waits is not claimed: nothing ends it while it waits.
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatus.Suspended, (await Jobs.GetAsync(enqueued, ct))!.Status);

        // The raise only releases the job: it is the claim that follows that reads the deadline.
        Assert.Equal(JobStatus.Ready, (await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct)).Status);
        await Runtime.RunOnceAsync(enqueued, ct).WaitAsync(SpecWaits.Gate, ct);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatus.Cancelled, snapshot!.Status);
        Assert.Equal(0, snapshot.FailureCount);
        Assert.Equal(2, snapshot.ExecutionNumber);
        Assert.False(await HasVariableAsync(enqueued.JobId, "ran-after", ct));
    }

    [Fact(DisplayName = "A restart of a job past its Strict deadline is rejected, and the job stays as it ended")]
    public async Task Restart_past_a_strict_deadline_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-strict-wait-probe", JobPayload.None), ct);
        await MakeOverdueAsync(enqueued.JobId, ct);
        await Runtime.RunOnceAsync(enqueued, ct).WaitAsync(SpecWaits.Gate, ct);
        Assert.Equal(JobStatus.Cancelled, (await Jobs.GetAsync(enqueued, ct))!.Status);

        // The deadline counts from the job's creation, so a restarted run would be cancelled again at admission: the
        // restart says so at once, and a new job is the way to try again.
        var restarted = await Jobs.RestartAsync(enqueued, ct: ct);
        Assert.Equal((ControlAction.Rejected, JobStatus.Cancelled), (restarted.Action, restarted.Status));
        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatus.Cancelled, snapshot!.Status);
        Assert.Equal(1, snapshot.ExecutionNumber);
    }

    [Fact(DisplayName = "Advisory never auto-terminates")]
    public async Task Advisory_runs_handler_even_when_overdue()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-advisory-probe", JobPayload.None), ct);

        await MakeOverdueAsync(enqueued.JobId, ct);
        await Runtime.RunOnceAsync(enqueued, ct).WaitAsync(SpecWaits.Gate, ct);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatus.Succeeded, snapshot!.Status);
        Assert.Equal(0, snapshot.FailureCount);

        // A read checks no fence, so any execution of the job reads its slot.
        var overdue = await CheckpointAccess.GetAsync(
            Services.GetRequiredService<ExecutionOperations>(),
            new ExecutionFence(enqueued.JobId, 0, 0),
            CheckpointKind.Variable,
            "overdue",
            ct
        );
        Assert.NotNull(overdue);

        var events = await GetEventsByJobId.Run(Services, enqueued.JobId, ct);
        Assert.DoesNotContain(events, e => e.Reason == EventReason.DeadlineExceeded);
    }

    [Fact(DisplayName = "A handler reads the job's creation time as the database stored it, in UTC")]
    public async Task A_handler_reads_the_jobs_creation_time()
    {
        var ct = TestContext.Current.CancellationToken;
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, namespaceId, ct);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-advisory-probe", JobPayload.None), ct);

        using var attempt = await ClaimedAttempt.ClaimAsync(
            Services,
            TestNamespace,
            namespaceId,
            "deadline-advisory-probe",
            enqueued,
            worker,
            ct
        );

        var created = (await Jobs.GetAsync(enqueued, ct))!.CreatedAtUtc;
        Assert.Equal((created, DateTimeKind.Utc), (attempt.Ctx.CreatedAtUtc, attempt.Ctx.CreatedAtUtc.Kind));
    }

    // The host's clock reads neither year, so an answer from it fails one row.
    [Theory(DisplayName = "A deadline is judged by the database's clock as the claim read it, whatever the host's clock reads")]
    [InlineData(2000, 1, false)]
    [InlineData(2100, -1, true)]
    public async Task A_deadline_is_judged_by_the_database_clock(int databaseYear, int deadlineInHours, bool overdue)
    {
        var ct = TestContext.Current.CancellationToken;
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, namespaceId, ct);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "deadline-advisory-probe", JobPayload.None), ct);
        var databaseNow = new DateTime(databaseYear, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var left = TimeSpan.FromHours(deadlineInHours);

        using var attempt = await ClaimedAttempt.ClaimAsync(
            Services,
            TestNamespace,
            namespaceId,
            "deadline-advisory-probe",
            enqueued,
            worker,
            ct,
            claimedAtUtc: databaseNow,
            deadlineAtUtc: databaseNow + left
        );

        Assert.Equal(overdue, attempt.Ctx.IsOverdue);
        Assert.InRange(attempt.Ctx.TimeUntilDeadline!.Value, left - SpecWaits.Gate, left);
    }

    // A read checks no fence, so any execution of the job reads its slot.
    private async Task<bool> HasVariableAsync(long jobId, string name, CancellationToken ct) =>
        await CheckpointAccess.GetAsync(
            Services.GetRequiredService<ExecutionOperations>(),
            new ExecutionFence(jobId, 0, 0),
            CheckpointKind.Variable,
            name,
            ct
        )
            is not null;

    /// <summary>
    /// Puts the job's deadline instant in the past. A whole-job deadline is
    /// <c>jobs.created_at_utc + deadline_seconds</c>, so moving the anchor back is the same state a
    /// probe with a one-second deadline reaches by being left alone, without spending the second: the
    /// subject here is what admission decides about an overdue job, never how the job got that way.
    /// </summary>
    private async Task MakeOverdueAsync(long jobId, CancellationToken ct)
    {
        // The anchor comes off the DATABASE clock, the one admission compares the derived deadline
        // against. Back-dating from this process's clock would fold container clock skew into the
        // stamp, and the amount of back-dating is not what makes this job overdue - the clock it is
        // measured from is.
        var anchor = (await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct)).AddMinutes(-5);
        var affected = await Db.From<JobEntity>()
            .Where(j => j.Id == jobId)
            .UpdateOnlyAsync(() => new JobEntity { CreatedAtUtc = anchor }, ct);
        Assert.Equal(1, affected);
    }
}
