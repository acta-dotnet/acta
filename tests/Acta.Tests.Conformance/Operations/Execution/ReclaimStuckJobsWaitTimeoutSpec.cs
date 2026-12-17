using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// Conformance for the one started attempt <c>reclaim_stuck_jobs</c> must not charge: the attempt that woke on a
/// wait deadline, flipped the awaited checkpoint to Expired, and then lost its worker. The surviving path hands
/// the handler its timed-out outcome with no budget spent, so a reclaim that charged it would let a crash
/// spend an attempt on a wait the deadline had already resolved. Reclaim recognizes the
/// case from state alone - a checkpoint of the job's own wait kinds, Expired, whose stored expiration is the
/// instant the suspend cached on the jobs_state row - and hands the job back Suspended on that same past
/// deadline, uncharged, for the replay to resolve as the waiting overload defines it.
///
/// <para>Only that attempt is free. The checkpoint carries the execution that expired it, so a later attempt, which
/// replays past the Expired checkpoint into the handler's own code, is charged when it loses its worker: a handler that
/// kills its worker after a timeout reaches MaxAttempts. The uncharged reclaim's event is alertable all the same.</para>
/// </summary>
[ConformanceSpec(
    "reclaim-wait-timeout.recovery",
    "Reclaiming a crashed timeout resolution costs the job no retry budget",
    Area = "Recovery",
    Contract = "A lost attempt that itself expired its awaited wait returns to Suspended uncharged with the job's incident raised, and a later lost attempt is charged."
)]
[Deploys("job-wait-signal-outcome", "job-wait-signal-outcome-then-hold", "job-wait-signal-timeout")]
public sealed class ReclaimStuckJobsWaitTimeoutSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ReclaimStuckJobsWaitTimeoutSpec>>
{
    [Fact(DisplayName = "A crash after the wait expired re-arms the job Suspended on the same deadline with no attempt charged")]
    public async Task Crash_after_the_wait_expired_is_reclaimed_without_charging_the_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);

        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-timeout", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        await ExpireWaitAsync(Db, enqueued.JobId, "go", ct);
        var deadline = (await ReadJobAsync(enqueued.JobId, ct)).NextRunAtUtc;

        // The claim the deadline earned, and then the last thing the lost worker durably did: the same
        // routine its replayed handler calls, flipping the overdue checkpoint to Expired. Everything after
        // that - the throw, the completion - died with the process.
        var lost = await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, worker, enqueued.JobId, ct);
        var resolved = await Services
            .GetRequiredService<SignalsOperations>()
            .WaitJobSignalAsync(lost, CheckpointKind.Signal, "go", timeoutSeconds: null, dueAtUtc: null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, resolved.Outcome);

        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);

        // Back where the deadline left it, minus a worker: Suspended on the same instant, unleased, and
        // owing nothing. Retention stays clear because nothing terminal happened.
        var reclaimed = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatus.Suspended, reclaimed.Status);
        Assert.Equal(0, reclaimed.FailureCount);
        Assert.Equal(deadline, reclaimed.NextRunAtUtc);
        Assert.Null(reclaimed.LeasedByWorkerId);
        Assert.Null(reclaimed.LeaseExpiresAtUtc);
        Assert.Null(reclaimed.RetentionUntilUtc);

        var recovery = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionOrphaned, ct);
        Assert.Equal(JobStatus.Suspended.Code, EventDetail(recovery, "to"));
        Assert.Equal(EventReason.LeaseExpired, EventDetail(recovery, "reason"));

        // The replay lands exactly what the surviving path would have landed, still budget-neutral.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var settled = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatus.Failed, settled.Status);
        Assert.Equal(0, settled.FailureCount);
        Assert.NotNull(settled.RetentionUntilUtc);
        Assert.Equal(EventReason.WaitTimedOut, EventDetail(await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct), "reason"));
    }

    [Fact(DisplayName = "A second crash after the wait expired is charged, so a handler that dies past a timeout spends its budget")]
    public async Task A_second_crash_after_the_wait_expired_is_charged()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-outcome", JobPayload.None), ct);
        await ReclaimAfterResolvedWaitAsync(enqueued, ns, ct);

        // The next attempt replays, reads the wait as the first left it, and dies in the code after it.
        var lost = await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, worker, enqueued.JobId, ct);
        var replayed = await Services
            .GetRequiredService<SignalsOperations>()
            .WaitJobSignalAsync(lost, CheckpointKind.Signal, "go", timeoutSeconds: null, dueAtUtc: null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, replayed.Outcome);
        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);

        var reclaimed = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal((JobStatus.Ready, 1), (reclaimed.Status, reclaimed.FailureCount));
    }

    [Fact(DisplayName = "A crash before the wait expired is charged and re-armed the ordinary way")]
    public async Task Crash_before_the_wait_expired_is_charged_like_any_lost_lease()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);

        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-timeout", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        await ExpireWaitAsync(Db, enqueued.JobId, "go", ct);

        // The worker died before its replay reached the wait, so the checkpoint never flipped. Nothing has
        // resolved, the replay still has its whole timeout to resolve, and the lost lease is charged.
        await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, worker, enqueued.JobId, ct);
        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);

        var reclaimed = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatus.Ready, reclaimed.Status);
        Assert.Equal(1, reclaimed.FailureCount);
        Assert.Equal(CheckpointStatus.Pending, (await ReadSignalsAsync(enqueued.JobId, ct)).Single().Status);
    }

    [Fact(DisplayName = "An expired checkpoint the handler already passed does not make a later crash free")]
    public async Task An_expired_checkpoint_the_handler_passed_does_not_excuse_a_later_crash()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);

        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal-outcome-then-hold", JobPayload.None),
            ct
        );
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        await ExpireWaitAsync(Db, enqueued.JobId, "go", ct);

        // The bounded wait answers TimedOut and the handler parks on a second, unbounded wait: the job now
        // carries an Expired checkpoint it walked past, which must not read as a deadline still resolving.
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(CheckpointStatus.Expired, (await ReadSignalsAsync(enqueued.JobId, ct)).Single(s => s.CheckpointName == "go").Status);

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "hold", JobPayload.None, ct: ct)).Action);
        await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, worker, enqueued.JobId, ct);
        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);

        // A released job, not a job waiting on a deadline: the lost lease is charged like any other.
        var reclaimed = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatus.Ready, reclaimed.Status);
        Assert.Equal(1, reclaimed.FailureCount);
    }

    [Fact(DisplayName = "The uncharged reclaim still opens an incident under the job's own alert profile")]
    public async Task The_uncharged_reclaim_is_still_visible_as_an_alert()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];

        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-timeout", JobPayload.None), ct);
        await ReclaimAfterResolvedWaitAsync(enqueued, ns, ct);

        // Spending no budget is what makes this the only place the loop can surface: the reclaim's
        // event lands Suspended rather than Ready, so the projector has to admit that shape or a
        // worker crashing on the same wait forever is a silent one.
        await RunAlertsAsync(enqueued.JobId, ns, ct);
        var raised = Assert.Single(await ReadAlertsAsync(ns, ct));
        Assert.Equal(enqueued.JobId, raised.JobId);
        Assert.Equal(AlertKind.FirstFailure, raised.Kind);
        Assert.Null(raised.ResolvedAtUtc);
    }

    [Fact(DisplayName = "A success after an uncharged reclaim resolves the incident it opened")]
    public async Task A_success_after_the_uncharged_reclaim_resolves_the_incident()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];

        // The handler reads the outcome and resumes past its expired wait, so this job is the one-off: one
        // worker died on the timeout resolution, the replay finished the work, and nothing is wrong any more.
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-outcome", JobPayload.None), ct);
        await ReclaimAfterResolvedWaitAsync(enqueued, ns, ct);

        await RunAlertsAsync(enqueued.JobId, ns, ct);
        Assert.Null(Assert.Single(await ReadAlertsAsync(ns, ct)).ResolvedAtUtc);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        var settled = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatus.Succeeded, settled.Status);
        Assert.Equal(0, settled.FailureCount);

        // The ordinary lifecycle closes it: the success is the recovery, so the incident the crash
        // opened is resolved rather than left for an operator to clear by hand.
        await RunAlertsAsync(enqueued.JobId, ns, ct);
        var resolved = Assert.Single(await ReadAlertsAsync(ns, ct));
        Assert.Equal(AlertKind.FirstFailure, resolved.Kind);
        Assert.NotNull(resolved.ResolvedAtUtc);
    }

    // The whole crash-after-the-flip staging, shared by the facts that go on to ask what it looked
    // like from outside: arm the wait, move it past its deadline, start it under a lease that is
    // already dead, make the flip the lost worker made, and sweep.
    private async Task ReclaimAfterResolvedWaitAsync(EnqueueJobResponse enqueued, int ns, CancellationToken ct)
    {
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        await ExpireWaitAsync(Db, enqueued.JobId, "go", ct);

        var lost = await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, worker, enqueued.JobId, ct);
        var resolved = await Services
            .GetRequiredService<SignalsOperations>()
            .WaitJobSignalAsync(lost, CheckpointKind.Signal, "go", timeoutSeconds: null, dueAtUtc: null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, resolved.Outcome);

        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);
        Assert.Equal(JobStatus.Suspended, (await ReadJobAsync(enqueued.JobId, ct)).Status);
    }

    private Task RunAlertsAsync(long jobId, int ns, CancellationToken ct) =>
        AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, ns, jobId, options: null, drain: null, ct);

    // Moves the wait past its deadline the way real time would: the checkpoint's stored expiration and the
    // job's cached claim instant both go into the past, and nothing else is touched.
    private static async Task ExpireWaitAsync(IDbSession db, long jobId, string name, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-1);
        await db.ExecuteRawAsync(
            "UPDATE {schema}.checkpoints SET due_at_utc = @p_due"
                + " WHERE job_id = @p_id AND checkpoint_kind_code = 20 /* CheckpointKind.Signal */ AND checkpoint_name = @p_name",
            ct,
            ("@p_due", past),
            ("@p_id", jobId),
            ("@p_name", name)
        );
        await db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET next_run_at_utc = @p_next WHERE job_id = @p_id",
            ct,
            ("@p_next", past),
            ("@p_id", jobId)
        );
    }
}
