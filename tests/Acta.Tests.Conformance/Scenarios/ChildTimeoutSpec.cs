using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for durable child-wait timeouts: <c>WaitChildAsync</c> rides the same expiration the
/// signal waits use, an expired child latch resolves TimedOut once, and the resolution cancels the
/// awaited child and its descendants without ever touching the parent. A child landing terminal after
/// the flip revives nothing.
/// </summary>
[ConformanceSpec(
    "child-jobs.wait-timeout",
    "A bounded child wait expires, cancels its subtree, and leaves the parent running",
    Area = "ChildJobs",
    Contract = "A bounded child wait resolves TimedOut once, cancels the awaited child and its descendants, and leaves the parent free to continue."
)]
[Deploys(
    "job-child-echo",
    "job-child-fail",
    "job-child-quick",
    "job-child-with-grandchild",
    "job-parent-one",
    "job-parent-try-wait-child",
    "job-parent-try-wait-child-subtree",
    "job-parent-try-wait-child-then-retry",
    "job-parent-try-wait-child-then-unbounded",
    "job-parent-try-wait-foreign-job",
    "job-wait-signal"
)]
public sealed class ChildTimeoutSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildTimeoutSpec>>
{
    [Fact(DisplayName = "A child that lands before the deadline resolves Completed with its succeeded outcome")]
    public async Task Child_before_the_deadline_resolves_completed()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartParentAsync("job-child-quick", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));

        // The child latch carries the deadline exactly as a signal checkpoint does, and the Suspended parent
        // caches it so the claim can wake at that instant.
        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(CheckpointKind.Child, latch.Kind);
        Assert.NotNull(latch.DueAtUtc);
        Assert.Equal(latch.DueAtUtc, (await ReadJobAsync(parent.JobId, ct)).NextRunAtUtc);

        var child = await OnlyChildAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(child, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildWaitReport>(parent, ct);
        Assert.False(report.TimedOut);
        Assert.True(report.Completed);
        Assert.Equal(child, report.ChildJobId);
        Assert.Equal(JobStatus.Succeeded, report.Outcome!.Status);
        Assert.True(report.Outcome.Succeeded);

        Assert.Equal(CheckpointStatus.Set, (await ReadSignalsAsync(parent.JobId, ct)).Single().Status);
        Assert.Equal(JobStatus.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(0, await CountReasonAsync(parent.JobId, EventReason.WaitTimedOut, ct));
        Assert.Equal(0, await CountReasonAsync(child, EventReason.WaitTimedOut, ct));
    }

    [Fact(DisplayName = "A child that lands after the deadline but before its parent re-enters still sets its latch")]
    public async Task Child_landing_past_the_deadline_before_the_re_entry_still_lands()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartParentAsync("job-child-quick", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var child = await OnlyChildAsync(parent.JobId, ct);
        await ExpireChildWaitAsync(Db, parent.JobId, child, ct);

        // A signal's deadline cuts a raise off. A child's does not: its work is done, and the parent has not timed out yet.
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(child, ct));
        Assert.Equal(CheckpointStatus.Set, (await ReadSignalsAsync(parent.JobId, ct)).Single().Status);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildWaitReport>(parent, ct);
        Assert.Equal((false, true), (report.TimedOut, report.Completed));
        Assert.Equal(0, await CountReasonAsync(parent.JobId, EventReason.WaitTimedOut, ct));
    }

    [Fact(DisplayName = "A child that fails or is cancelled before the deadline rides its status back to the parent")]
    public async Task Child_status_before_the_deadline_rides_back_to_the_parent()
    {
        var ct = TestContext.Current.CancellationToken;

        var failing = await StartParentAsync("job-child-fail", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(failing, ct));
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(await OnlyChildAsync(failing.JobId, ct), ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(failing, ct));
        var failed = await Jobs.GetResultAsync<ChildWaitReport>(failing, ct);
        Assert.True(failed.Completed);
        Assert.Equal(JobStatus.Failed, failed.Outcome!.Status);

        var cancelled = await StartParentAsync("job-wait-signal", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(cancelled, ct));
        var child = await OnlyChildAsync(cancelled.JobId, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(child), "superseded", ct: ct)).Action);

        // The cancel raised the latch, so the parent is Ready without its deadline ever mattering.
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(cancelled, ct));
        var stopped = await Jobs.GetResultAsync<ChildWaitReport>(cancelled, ct);
        Assert.True(stopped.Completed);
        Assert.Equal(JobStatus.Cancelled, stopped.Outcome!.Status);
    }

    [Fact(DisplayName = "An expired child wait cancels the awaited subtree, spares the sibling, and leaves the parent running")]
    public async Task Expired_child_wait_cancels_the_subtree_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-try-wait-child-subtree", JobPayload.None),
            ct
        );
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));

        var children = await ChildIdsAsync(parent.JobId, ct);
        var slow = children["slow"];
        var sibling = children["sibling"];
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(slow, ct));
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(sibling, ct));
        var grandchild = await OnlyChildAsync(slow, ct);

        await ExpireChildWaitAsync(Db, parent.JobId, slow, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        // The parent is the one thing a child timeout must never touch: it resumed, ran the code after
        // the wait, and landed terminal on its own terms with an untouched failure budget.
        var parentJob = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatus.Succeeded, parentJob.Status);
        Assert.Equal(0, parentJob.FailureCount);
        Assert.Equal(1, await CountVariableAsync(parent.JobId, "ran.after", ct));
        Assert.Equal(1, await CountEventsAsync(parent.JobId, EventCode.JobNoteRecorded, ct));
        Assert.Equal(0, await CountEventsAsync(parent.JobId, EventCode.JobCancelled, ct));

        var report = await Jobs.GetResultAsync<ChildWaitReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.False(report.Completed);
        Assert.Equal(slow, report.ChildJobId);
        Assert.Null(report.Outcome);

        // The expiry reaches the parent's timeline once, naming the child as the parent named it.
        var expired = await ReadSingleEventAsync(parent.JobId, EventCode.JobWaitExpired, ct);
        Assert.Equal("The wait for child 'slow' expired.", expired.EventMessage);
        Assert.Equal(("child", "slow"), (EventDetail(expired, "kind"), EventDetail(expired, "name")));
        Assert.Equal(new JobRef((await ReadJobAsync(slow, ct)).JobRef).ToString(), EventDetail(expired, "child"));

        foreach (var cancelledId in (long[])[slow, grandchild])
        {
            var job = await ReadJobAsync(cancelledId, ct);
            Assert.Equal(JobStatus.Cancelled, job.Status);
            Assert.Equal(1, await CountEventsAsync(cancelledId, EventCode.JobCancelled, ct));
            var cancel = await ReadLatestEventAsync(cancelledId, EventCode.JobCancelled, ct);
            Assert.Equal(EventReason.WaitTimedOut, EventDetail(cancel, "reason"));
        }

        // The cascade walks the awaited child's subtree, never the parent's other branches.
        Assert.Equal(JobStatus.Suspended, (await ReadJobAsync(sibling, ct)).Status);
        Assert.Equal(0, await CountEventsAsync(sibling, EventCode.JobCancelled, ct));
        var slowLatch = await ChildLatchNameAsync(Db, slow, ct);
        Assert.Equal(
            CheckpointStatus.Expired,
            (await ReadSignalsAsync(parent.JobId, ct)).Single(s => s.CheckpointName == slowLatch).Status
        );
    }

    [Fact(DisplayName = "A parent that timed out on one child stays active and joins a replacement child")]
    public async Task Parent_starts_a_replacement_child_after_a_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, first) = await DriveToChildTimeoutAsync(ct);

        Assert.Equal(JobStatus.Cancelled, (await ReadJobAsync(first, ct)).Status);
        Assert.Equal(JobStatus.Suspended, (await ReadJobAsync(parent.JobId, ct)).Status);

        var second = (await ChildIdsAsync(parent.JobId, ct))["second"];
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(second, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildWaitReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.Equal(first, report.ChildJobId);
        Assert.Equal(second, report.Outcome!.ChildJobId);
        Assert.Equal(JobStatus.Succeeded, report.Outcome.Status);
        Assert.Equal(JobStatus.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(0, (await ReadJobAsync(parent.JobId, ct)).FailureCount);
    }

    [Fact(DisplayName = "A replay over an expired child latch re-runs the cancel as a no-op and still resolves TimedOut")]
    public async Task Replay_re_runs_the_cancel_as_a_no_op()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, first) = await DriveToChildTimeoutAsync(ct);
        Assert.Equal(1, await CountEventsAsync(first, EventCode.JobCancelled, ct));

        // Crash-replay the parent from the top: the checkpoint is Expired, so the wait re-derives TimedOut and
        // the cancel runs again against a terminal child, which must add nothing to the ledger.
        await SetJobStatusReadyAsync(Db, parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));

        Assert.Equal(1, await CountEventsAsync(first, EventCode.JobCancelled, ct));
        Assert.Equal(JobStatus.Cancelled, (await ReadJobAsync(first, ct)).Status);
        Assert.Equal(2, (await ChildIdsAsync(parent.JobId, ct)).Count);

        var second = (await ChildIdsAsync(parent.JobId, ct))["second"];
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(second, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));
        Assert.True((await Jobs.GetResultAsync<ChildWaitReport>(parent, ct)).TimedOut);
        Assert.Equal(1, await CountEventsAsync(first, EventCode.JobCancelled, ct));
    }

    [Fact(DisplayName = "A child landing terminal on an expired latch writes no checkpoint, releases no parent, and says so")]
    public async Task Late_child_completion_cannot_revive_an_expired_latch()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartParentAsync("job-child-quick", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var child = await OnlyChildAsync(parent.JobId, ct);

        // Stage the interleaving the checkpoint lock arbitrates: the parent's wait already flipped the latch
        // Expired, and the child's completion transaction only starts afterwards.
        await ForceLatchExpiredAsync(Db, parent.JobId, child, ct);
        var before = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(child, ct));

        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(CheckpointStatus.Expired, latch.Status);
        Assert.Equal(0, latch.ValueFormatId);

        var after = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatus.Suspended, after.Status);
        Assert.Equal(before.NextRunAtUtc, after.NextRunAtUtc);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(0, await CountEventsAsync(parent.JobId, EventCode.JobResumed, ct));

        // The completion changed nothing, but it happened: the timeline says so and says why, or an
        // operator sees a succeeded child beside a parent its outcome never reached.
        var raised = await ReadSingleEventAsync(parent.JobId, EventCode.JobSignalRaised, ct);
        Assert.Contains("already expired", raised.EventMessage ?? "", StringComparison.Ordinal);

        // The parent still resolves TimedOut, and its cancel of an already-succeeded child is rejected.
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));
        Assert.True((await Jobs.GetResultAsync<ChildWaitReport>(parent, ct)).TimedOut);
        Assert.Equal(JobStatus.Succeeded, (await ReadJobAsync(child, ct)).Status);
        Assert.Equal(0, await CountEventsAsync(child, EventCode.JobCancelled, ct));
    }

    [Fact(DisplayName = "A timed-out child lands Cancelled budget-neutrally with its retention stamped")]
    public async Task Timed_out_child_is_retention_eligible()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartParentAsync("job-wait-signal", ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var child = await OnlyChildAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(child, ct));

        await ExpireChildWaitAsync(Db, parent.JobId, child, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        // The terminal landing is what makes the abandoned child reachable by retention at all; a child
        // left Suspended forever is exactly the leak this slice exists to close.
        var job = await ReadJobAsync(child, ct);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.NotNull(job.RetentionUntilUtc);
        Assert.Equal(0, job.FailureCount);
        Assert.Null(job.LeasedByWorkerId);

        var cancel = await ReadLatestEventAsync(child, EventCode.JobCancelled, ct);
        Assert.Equal(EventReason.WaitTimedOut, EventDetail(cancel, "reason"));
        Assert.Equal("Parent's child wait timed out.", cancel.EventMessage);
    }

    [Fact(DisplayName = "An unbounded wait replayed over an expired child latch resumes with the timed-out outcome")]
    public async Task Unbounded_replay_over_an_expired_latch_resumes_with_the_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-try-wait-child-then-unbounded", JobPayload.None),
            ct
        );
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var child = await OnlyChildAsync(parent.JobId, ct);

        // The bounded wait resolves TimedOut and the handler parks, so the job is alive and Suspended
        // while its child latch is already Expired.
        await ExpireChildWaitAsync(Db, parent.JobId, child, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(JobStatus.Suspended, (await ReadJobAsync(parent.JobId, ct)).Status);

        // Releasing the park replays the handler over the same latch with the unbounded overload. A child
        // wait answers an outcome either way, so the expiry reaches the handler as TimedOut and the parent
        // runs on; the cancel of the child it re-runs is a no-op.
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(parent, "hold", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        var job = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(0, job.FailureCount);
        Assert.Equal(1, await CountEventsAsync(parent.JobId, EventCode.JobNoteRecorded, ct));
        var childLatch = await ChildLatchNameAsync(Db, child, ct);
        Assert.Equal(
            CheckpointStatus.Expired,
            (await ReadSignalsAsync(parent.JobId, ct)).Single(s => s.CheckpointName == childLatch).Status
        );
        Assert.Equal(JobStatus.Cancelled, (await ReadJobAsync(child, ct)).Status);
        Assert.Equal(1, await CountEventsAsync(child, EventCode.JobCancelled, ct));
    }

    [Fact(DisplayName = "A bounded wait on a job that is not this job's child times out without cancelling it")]
    public async Task Wait_on_a_foreign_job_times_out_and_cancels_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var foreign = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(foreign, ct));

        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(
                TestNamespace,
                "job-parent-try-wait-foreign-job",
                JobPayload.Json(new TryWaitForeignStart(foreign.JobId, foreign.JobRef))
            ),
            ct
        );
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));

        // Nothing raises a latch for a job that was never started here, so this wait can do nothing but
        // expire. That makes a caller bug reach the cancel path by construction, which is why the
        // parentage guard exists rather than trusting the id.
        await ExpireChildWaitAsync(Db, parent.JobId, foreign.JobId, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildWaitReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.Equal(foreign.JobId, report.ChildJobId);
        Assert.Equal(JobStatus.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
        // A job the parent did not start has no name the parent gave it, so the timeline names it by its ref.
        Assert.Equal(
            $"Child {foreign.JobRef} pending.",
            (await ReadLatestEventAsync(parent.JobId, EventCode.JobSuspended, ct)).EventMessage
        );
        Assert.Equal(
            $"The wait for child {foreign.JobRef} expired.",
            (await ReadSingleEventAsync(parent.JobId, EventCode.JobWaitExpired, ct)).EventMessage
        );

        var untouched = await ReadJobAsync(foreign.JobId, ct);
        Assert.Equal(JobStatus.Suspended, untouched.Status);
        Assert.Null(untouched.RetentionUntilUtc);
        Assert.Equal(0, await CountEventsAsync(foreign.JobId, EventCode.JobCancelled, ct));
        Assert.Equal(0, await CountReasonAsync(foreign.JobId, EventReason.WaitTimedOut, ct));
    }

    [Fact(DisplayName = "An unbounded child wait still suspends with no due instant and stays unclaimable")]
    public async Task Unbounded_child_wait_keeps_its_old_shape()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));

        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(CheckpointKind.Child, latch.Kind);
        Assert.Equal(CheckpointStatus.Pending, latch.Status);
        Assert.Null(latch.DueAtUtc);

        var job = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatus.Suspended, job.Status);
        Assert.Null(job.NextRunAtUtc);

        // The claim admits due Suspended rows, but a NULL next run stays Ready-only: an unbounded child
        // wait must park until its child's latch releases it.
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(parent, ct));
    }

    private async Task<EnqueueJobResponse> StartParentAsync(string childJobName, CancellationToken ct) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-try-wait-child", JobPayload.Json(new TryWaitChildStart(childJobName))),
            ct
        );

    // Drives the retry probe to the instant after its bounded wait expired: the first child is
    // cancelled, the replacement is started, and the parent is parked on the replacement's latch.
    private async Task<(EnqueueJobResponse Parent, long First)> DriveToChildTimeoutAsync(CancellationToken ct)
    {
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-try-wait-child-then-retry", JobPayload.None),
            ct
        );
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        var first = (await ChildIdsAsync(parent.JobId, ct))["first"];
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(first, ct));

        await ExpireChildWaitAsync(Db, parent.JobId, first, ct);
        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(parent, ct));
        return (parent, first);
    }

    private async Task<long> OnlyChildAsync(long parentId, CancellationToken ct) =>
        Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parentId).ToListAsync(ct)).Id;

    private async Task<IReadOnlyDictionary<string, long>> ChildIdsAsync(long parentId, CancellationToken ct)
    {
        var children = await Db.From<JobEntity>().Where(j => j.ParentJobId == parentId).ToListAsync(ct);
        return children.ToDictionary(j => j.IdempotencyKey!, j => j.Id, StringComparer.Ordinal);
    }

    // Moves the child wait past its deadline the way real time would: the latch's stored expiration and
    // the parent's cached claim instant both go into the past, and nothing else is touched.
    internal static async Task ExpireChildWaitAsync(IDbSession db, long parentId, long childId, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-1);
        await db.ExecuteRawAsync(
            "UPDATE {schema}.checkpoints SET due_at_utc = @p_due"
                + " WHERE job_id = @p_id AND checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND checkpoint_name = @p_name",
            ct,
            ("@p_due", past),
            ("@p_id", parentId),
            ("@p_name", await ChildLatchNameAsync(db, childId, ct))
        );
        await db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET next_run_at_utc = @p_next WHERE job_id = @p_id",
            ct,
            ("@p_next", past),
            ("@p_id", parentId)
        );
    }

    /// <summary>The name of the latch a parent holds on the child <paramref name="childId"/>, by the child's ref.</summary>
    internal static async Task<string> ChildLatchNameAsync(IDbSession db, long childId, CancellationToken ct) =>
        RaiseChildLatch.Name((await db.From<JobEntity>().Where(j => j.Id == childId).SingleOrDefaultAsync(ct))!.JobRef);

    // Puts the latch straight into the state a resolved timeout leaves behind, without running the
    // parent: the only way to let a child complete strictly after the flip and strictly before the
    // parent acts on it.
    private static async Task ForceLatchExpiredAsync(IDbSession db, long parentId, long childId, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-1);
        await db.ExecuteRawAsync(
            "UPDATE {schema}.checkpoints SET checkpoint_status_code = @p_status, due_at_utc = @p_due "
                + "WHERE job_id = @p_id AND checkpoint_kind_code = 50 /* CheckpointKind.Child */ AND checkpoint_name = @p_name",
            ct,
            ("@p_status", (byte)CheckpointStatus.Expired),
            ("@p_due", past),
            ("@p_id", parentId),
            ("@p_name", await ChildLatchNameAsync(db, childId, ct))
        );
        await db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET next_run_at_utc = @p_next WHERE job_id = @p_id",
            ct,
            ("@p_next", past),
            ("@p_id", parentId)
        );
    }

    private static Task SetJobStatusReadyAsync(IDbSession db, long jobId, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = @p_now WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatus.Ready),
            ("@p_now", DateTime.UtcNow.AddMinutes(-1)),
            ("@p_id", jobId)
        );
}
