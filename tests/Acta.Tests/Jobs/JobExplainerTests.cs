using Xunit;

namespace Acta.Tests.Jobs;

public class JobExplainerTests
{
    private static readonly DateTime Now = new(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly WorkerRef LeaseWorkerRef = new(new Guid("019826f0-0000-7000-8000-000000000011"));

    // A child the parent gave no name, or one since purged: the latch's own name is all the explainer has.
    private const string UnnamedRef = "job_019826f0000070008000000000004242";
    private const string UnnamedLatch = "sys.child.019826f0000070008000000000004242";

    private static ExplainJobHeaderRow Header(
        JobStatus status,
        JobKind kind = JobKind.Ordinary,
        int failureCount = 0,
        int maxAttempts = 3,
        DateTime? nextRunAtUtc = null,
        int? leasedByWorkerId = null,
        DateTime? leaseExpiresAtUtc = null,
        string? workerDeploymentVersion = null,
        WorkerStatus? workerStatus = null,
        DateTime? workerLastSeenAtUtc = null,
        string? latestReason = null,
        string? latestReasonMessage = null,
        string? latestReasonActor = null,
        string? lastExecutedByWorkerVersion = null,
        WorkerRef? leasedByWorkerRef = null,
        WorkerRef? lastExecutedByWorkerRef = null,
        // Retention deletes workers rows, so a jobs_state/events worker id can outlive its row. The LEFT
        // JOINs then yield neither a ref nor a deployment version while the id still points somewhere.
        bool workerRowPurged = false,
        DefinitionStatus definitionStatus = DefinitionStatus.Active,
        int orphanedExecutions = 0,
        int failedExecutions = 0,
        JobRef? blockedBehindJobRef = null,
        JobStatus? blockedBehindStatus = null
    ) =>
        new(
            JobId: 4821,
            JobRef: JobRef.New(),
            JobNamespace: "payments",
            JobName: "checkout",
            Kind: kind,
            Status: status,
            FailureCount: failureCount,
            MaxAttemptsEffective: maxAttempts,
            NextRunAtUtc: nextRunAtUtc,
            LeasedByWorkerId: leasedByWorkerId,
            LeaseExpiresAtUtc: leaseExpiresAtUtc,
            WorkerDeploymentVersion: workerRowPurged ? null : workerDeploymentVersion,
            WorkerStatus: workerStatus,
            WorkerLastSeenAtUtc: workerLastSeenAtUtc,
            LatestReasonMessage: latestReasonMessage,
            LatestReasonActor: latestReasonActor,
            LatestReasonDetailsFormatId: latestReason is null ? null : JobPayloadFormat.Json.Id,
            LatestReasonDetails: EventDetails.Write(("reason", latestReason)),
            LastExecutedByWorkerVersion: workerRowPurged ? null : lastExecutedByWorkerVersion,
            // The SQL LEFT JOINs produce a ref exactly when the id is present and its row still exists,
            // so the fixture mirrors that.
            LeasedByWorkerRef: workerRowPurged ? null : leasedByWorkerRef ?? (leasedByWorkerId is null ? null : LeaseWorkerRef),
            LastExecutedByWorkerRef: workerRowPurged ? null : lastExecutedByWorkerRef,
            DefinitionStatus: definitionStatus,
            OrphanedExecutions: orphanedExecutions,
            FailedExecutions: failedExecutions,
            BlockedBehindJobRef: blockedBehindJobRef,
            BlockedBehindStatus: blockedBehindStatus
        );

    private static ExplainJobRows Data(
        ExplainJobHeaderRow header,
        IReadOnlyList<ExplainJobStepRow>? steps = null,
        IReadOnlyList<ExplainJobCheckpointRow>? checkpoints = null
    ) => new(header, steps ?? [], checkpoints ?? []);

    private static ExplainJobCheckpointRow Checkpoint(
        CheckpointKind kind,
        string name,
        CheckpointStatus? state,
        DateTime? dueAtUtc = null
    ) => new(kind, name, state, dueAtUtc);

    private static void AssertMoves(ExplainJobResponse x, params (string Kind, string Description)[] expected) =>
        Assert.Equal(expected, x.NextActions.Select(a => (a.Kind, a.Description)));

    [Fact]
    public void An_explanation_keeps_the_newest_steps_and_flags_the_rest()
    {
        // As the read hands them over: the newest StepLimit + 1, in creation order.
        var steps = Enumerable
            .Range(0, ExplainJobHandler.StepLimit + 1)
            .Select(i => new ExplainJobStepRow($"step-{i:D3}", StepStatus.Succeeded, null))
            .ToList();

        var cut = ExplainJobHandler.Explain(Data(Header(JobStatus.Executing), steps), Now);
        var whole = ExplainJobHandler.Explain(Data(Header(JobStatus.Executing), steps[1..]), Now);

        Assert.True(cut.StepsHasMore);
        Assert.Equal(ExplainJobHandler.StepLimit, cut.Steps.Count);
        Assert.Equal("step-001", cut.Steps[0].Name);
        Assert.False(whole.StepsHasMore);
        Assert.Equal(ExplainJobHandler.StepLimit, whole.Steps.Count);
    }

    [Fact]
    public void Suspended_on_signal_names_the_signal_and_offers_raise_or_cancel()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            checkpoints: [Checkpoint(CheckpointKind.Signal, "fraud-review", CheckpointStatus.Pending)]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.NotNull(x.ActiveWait);
        Assert.Equal(CheckpointKind.Signal, x.ActiveWait!.Kind);
        Assert.Equal("fraud-review", x.ActiveWait.Name);
        Assert.Equal("Suspended, waiting for signal \"fraud-review\".", x.Headline);
        AssertMoves(x, ("raise-signal", "raise signal \"fraud-review\""), ("cancel", "cancel the job"));
        Assert.Null(x.Lease);
    }

    [Fact]
    public void Suspended_on_a_bounded_signal_names_the_instant_it_times_out()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            checkpoints: [Checkpoint(CheckpointKind.Signal, "fraud-review", CheckpointStatus.Pending, Now.AddMinutes(30))]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        // An absolute instant, not "in 30m": an operator diaries against the deadline, and the phrase
        // has to stay true after the explanation is pasted somewhere.
        Assert.Equal(Now.AddMinutes(30), x.ActiveWait!.DueAtUtc);
        Assert.Equal(
            $"Suspended, waiting for signal \"fraud-review\"; times out at {Now.AddMinutes(30):yyyy-MM-dd HH:mm:ss.fff}Z.",
            x.Headline
        );
        Assert.Contains(x.NextActions, a => a.Kind == "raise-signal");
    }

    [Fact]
    public void A_child_wait_reads_by_the_name_its_parent_gave_the_child()
    {
        var named = new ExplainJobCheckpointRow(CheckpointKind.Child, UnnamedLatch, CheckpointStatus.Pending, null, ChildName: "refund");

        Assert.Equal("refund", ExplainJobHandler.Explain(Data(Header(JobStatus.Suspended), checkpoints: [named]), Now).ActiveWait!.Name);
    }

    [Fact]
    public void Suspended_on_an_unbounded_child_wait_names_the_child_and_says_it_has_no_deadline()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            checkpoints: [Checkpoint(CheckpointKind.Child, UnnamedLatch, CheckpointStatus.Pending)]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal(CheckpointKind.Child, x.ActiveWait!.Kind);
        Assert.Equal(UnnamedLatch, x.ActiveWait.Name);
        // The ref is what an operator can look up; the slot's spelling is framework bookkeeping.
        Assert.Equal($"Suspended, waiting for child {UnnamedRef}; no timeout, so it waits until the child completes.", x.Headline);
        // No raise-signal: the sys.child latch is framework-owned and RaiseSignalAsync rejects the name, so proposing a
        // raise would send an operator at a verb that cannot work. A purged child's latch still names it, so the
        // advice looks it up by the ref the CLI takes.
        AssertMoves(
            x,
            ("none", $"no action needed - it resumes when child {UnnamedRef} reaches a terminal status"),
            ("inspect-timeline", $"inspect child {UnnamedRef} with 'jobs explain {UnnamedRef}'"),
            ("cancel", "cancel the job if the wait is no longer needed")
        );
    }

    [Fact]
    public void A_child_latch_that_names_no_ref_is_shown_verbatim_and_explained_without_one()
    {
        var data = Data(Header(JobStatus.Suspended), checkpoints: [Checkpoint(CheckpointKind.Child, "approval", CheckpointStatus.Pending)]);

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal("Suspended, waiting for child \"approval\"; no timeout, so it waits until the child completes.", x.Headline);
        Assert.Contains(x.NextActions, a =>
            a.Kind == "inspect-timeline" && a.Description == "inspect child \"approval\" with 'jobs explain'"
        );
    }

    [Fact]
    public void Suspended_on_a_bounded_child_wait_names_the_instant_it_times_out()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            checkpoints: [Checkpoint(CheckpointKind.Child, UnnamedLatch, CheckpointStatus.Pending, Now.AddMinutes(30))]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal(Now.AddMinutes(30), x.ActiveWait!.DueAtUtc);
        Assert.Contains($"waiting for child {UnnamedRef}", x.Headline, StringComparison.Ordinal);
        // Same absolute-instant shape the bounded signal wait prints, for the same reason.
        Assert.Contains($"times out at {Now.AddMinutes(30):yyyy-MM-dd HH:mm:ss.fff}Z", x.Headline, StringComparison.Ordinal);
        Assert.DoesNotContain("until the child completes", x.Headline, StringComparison.Ordinal);
    }

    [Fact]
    public void Suspended_on_timer_reports_due_and_does_not_prescribe_a_signal()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            checkpoints: [Checkpoint(CheckpointKind.Timer, "acta.sleep", CheckpointStatus.Pending, Now.AddMinutes(30))]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal(CheckpointKind.Timer, x.ActiveWait!.Kind);
        Assert.Equal(Now.AddMinutes(30), x.ActiveWait.DueAtUtc);
        Assert.Equal("Suspended on durable sleep \"acta.sleep\", due in 30m.", x.Headline);
        AssertMoves(
            x,
            ("none", "no action needed - it resumes when the timer is due"),
            ("cancel", "cancel the job if the wait is no longer needed")
        );
    }

    [Fact]
    public void A_sleeping_job_reads_ready_and_names_its_timer_as_the_active_wait()
    {
        // A durable sleep re-arms the job Ready at its timer's due instant, so the status alone looks like a schedule.
        var data = Data(
            Header(JobStatus.Ready, nextRunAtUtc: Now.AddMinutes(30)),
            checkpoints:
            [
                // An earlier sleep the job already woke from.
                Checkpoint(CheckpointKind.Timer, "warm-up", CheckpointStatus.Succeeded, Now.AddMinutes(-5)),
                Checkpoint(CheckpointKind.Timer, "cool-down", CheckpointStatus.Pending, Now.AddMinutes(30)),
            ]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal(CheckpointKind.Timer, x.ActiveWait!.Kind);
        Assert.Equal("cool-down", x.ActiveWait.Name);
        Assert.Equal("Ready, sleeping on durable timer \"cool-down\", due in 30m.", x.Headline);
    }

    [Fact]
    public void Suspended_with_missing_wait_details_points_to_the_timeline()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Suspended)), Now);

        Assert.Null(x.ActiveWait);
        Assert.Equal("Suspended, but no pending signal, child, or timer checkpoint was found.", x.Headline);
        AssertMoves(x, ("inspect-timeline", "inspect the timeline with 'jobs events'"), ("cancel", "cancel the job"));
    }

    [Fact]
    public void Executing_with_a_live_lease_names_the_worker_and_needs_no_action()
    {
        var data = Data(
            Header(
                JobStatus.Executing,
                leasedByWorkerId: 17,
                leaseExpiresAtUtc: Now.AddMinutes(2),
                workerDeploymentVersion: "payments-v42",
                workerStatus: WorkerStatus.Active,
                workerLastSeenAtUtc: Now.AddSeconds(-12)
            )
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.NotNull(x.Lease);
        Assert.False(x.Lease!.Expired);
        Assert.Equal(17, x.Lease.WorkerId);
        Assert.Equal("payments-v42", x.Lease.WorkerVersion);
        // The version is the build the worker runs, not its name: every worker of a deploy shares it.
        Assert.Equal($"Executing on worker {LeaseWorkerRef} (version payments-v42). Lease expires in 2m.", x.Headline);
        Assert.Equal(LeaseWorkerRef, x.Lease.WorkerRef);
        AssertMoves(x, ("none", "no action needed unless the job exceeds its expected runtime"));
    }

    [Fact]
    public void A_lease_with_no_expiry_and_no_version_names_only_the_worker()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Executing, leasedByWorkerId: 17, workerDeploymentVersion: "")), Now);

        Assert.Equal($"Executing on worker {LeaseWorkerRef}.", x.Headline);
        Assert.Null(x.Lease!.WorkerVersion);
        Assert.Equal(
            "The lease is valid; if its worker has stopped, recovery reclaims the job on its first pass after the lease lapses.",
            x.Lease.RecoveryExpectation
        );
    }

    [Fact]
    public void A_lease_whose_worker_row_was_purged_keeps_the_lease_but_fabricates_no_ref()
    {
        // jobs_state still names a holder, but retention deleted that workers row: the lease timings stay
        // meaningful while the holder becomes unidentifiable. The prose must never print the internal id
        // and must never mint an all-zero ref.
        var data = Data(
            Header(
                JobStatus.Executing,
                leasedByWorkerId: 17,
                leaseExpiresAtUtc: Now.AddMinutes(2),
                workerDeploymentVersion: "payments-v42",
                lastExecutedByWorkerVersion: "payments-v42",
                workerRowPurged: true
            )
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.NotNull(x.Lease);
        Assert.Null(x.Lease!.WorkerRef);
        Assert.Null(x.Lease.WorkerVersion);
        Assert.Equal(17, x.Lease.WorkerId);
        Assert.False(x.Lease.Expired);
        Assert.Contains("Executing on an unknown worker", x.Headline);
        Assert.DoesNotContain("17", x.Headline);
        Assert.Null(x.LastExecutedBy);
    }

    [Fact]
    public void A_success_after_lost_attempts_says_how_many_it_lost()
    {
        var recovered = Data(Header(JobStatus.Succeeded, orphanedExecutions: 1, failedExecutions: 2));

        Assert.Equal("Succeeded after 1 lost lease and 2 failed attempts.", ExplainJobHandler.Explain(recovered, Now).Headline);
        Assert.Equal(
            "Succeeded after 2 lost leases and 1 failed attempt.",
            ExplainJobHandler.Explain(Data(Header(JobStatus.Succeeded, orphanedExecutions: 2, failedExecutions: 1)), Now).Headline
        );
        var clean = ExplainJobHandler.Explain(Data(Header(JobStatus.Succeeded)), Now);
        Assert.Equal("Succeeded.", clean.Headline);
        AssertMoves(clean, ("inspect-timeline", "inspect the event timeline if needed"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_live_lease_on_sqlite_also_names_the_release_at_a_restart(bool sqlite)
    {
        var data = Data(Header(JobStatus.Executing, leasedByWorkerId: 17, leaseExpiresAtUtc: Now.AddMinutes(2)));

        var recovery = ExplainJobHandler.Explain(data, Now, sqlite).Lease!.RecoveryExpectation;

        var restart = sqlite ? ", or at once when a host starts on this machine after that worker's process ended" : "";
        Assert.Equal(
            $"The lease is valid until {Now.AddMinutes(2):yyyy-MM-dd HH:mm:ss.fff}Z; if its worker has stopped, recovery reclaims the job on its first pass after that{restart}.",
            recovery
        );
    }

    [Fact]
    public void Executing_with_an_expired_lease_reports_the_lapse_and_expects_recovery_to_ready()
    {
        var data = Data(
            Header(
                JobStatus.Executing,
                failureCount: 0,
                maxAttempts: 3,
                leasedByWorkerId: 17,
                leaseExpiresAtUtc: Now.AddMinutes(-2),
                workerDeploymentVersion: "payments-v42",
                workerStatus: WorkerStatus.Active,
                workerLastSeenAtUtc: Now.AddMinutes(-4)
            )
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.True(x.Lease!.Expired);
        Assert.Equal("Executing, but its lease expired 2m ago; its worker was last seen 4m ago.", x.Headline);
        Assert.Contains("Ready", x.Lease.RecoveryExpectation);
        AssertMoves(
            x,
            ("wait-recovery", "wait for crash recovery to reclaim the job on its next pass"),
            ("cancel", "cancel the job if it should not continue")
        );
        Assert.False(x.Lease.WorkerDead);
    }

    [Fact]
    public void An_expired_lease_whose_worker_was_never_seen_reports_only_the_lapse()
    {
        var data = Data(Header(JobStatus.Executing, leasedByWorkerId: 17, leaseExpiresAtUtc: Now.AddMinutes(-2)));

        Assert.Equal("Executing, but its lease expired 2m ago.", ExplainJobHandler.Explain(data, Now).Headline);
    }

    [Fact]
    public void Expired_lease_past_the_retry_budget_expects_recovery_to_fail_it()
    {
        var data = Data(
            Header(
                JobStatus.Executing,
                failureCount: 2,
                maxAttempts: 3,
                leasedByWorkerId: 17,
                leaseExpiresAtUtc: Now.AddMinutes(-1),
                workerStatus: WorkerStatus.Dead,
                workerLastSeenAtUtc: Now.AddMinutes(-6)
            )
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Contains("Failed", x.Lease!.RecoveryExpectation);
        Assert.True(x.Lease.WorkerDead);
    }

    [Fact]
    public void Expired_lease_past_the_retry_budget_on_a_permanent_slot_expects_recovery_to_idle_it()
    {
        var data = Data(
            Header(
                JobStatus.Executing,
                JobKind.Permanent,
                failureCount: 2,
                maxAttempts: 3,
                leasedByWorkerId: 17,
                leaseExpiresAtUtc: Now.AddMinutes(-1),
                workerStatus: WorkerStatus.Dead,
                workerLastSeenAtUtc: Now.AddMinutes(-6)
            )
        );

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Contains("return it to Idle", x.Lease!.RecoveryExpectation);
        Assert.DoesNotContain("mark it Failed", x.Lease.RecoveryExpectation);
    }

    [Fact]
    public void Failed_surfaces_the_latest_reason_and_offers_timeline_and_restart()
    {
        var data = Data(Header(JobStatus.Failed, latestReasonMessage: "boom in handler"));

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal("boom in handler", x.Reason);
        Assert.Equal("Failed.", x.Headline);
        AssertMoves(
            x,
            ("inspect-timeline", "inspect the timeline with 'jobs events'"),
            ("restart", "restart the job only after the underlying cause is fixed")
        );
    }

    // The failure count is what MaxAttempts is compared with, and it reaches the budget only when the retries ran out. A
    // handler's own fail or an exception that is never retried leaves it short, so it does not say how many attempts ran.
    [Fact]
    public void A_one_shot_job_that_spent_its_budget_says_so_in_its_headline()
    {
        var spent = ExplainJobHandler.Explain(Data(Header(JobStatus.Failed, failureCount: 3, maxAttempts: 3)), Now);
        var single = ExplainJobHandler.Explain(Data(Header(JobStatus.Failed, failureCount: 1, maxAttempts: 1)), Now);
        var notRetried = ExplainJobHandler.Explain(Data(Header(JobStatus.Failed, failureCount: 1, maxAttempts: 3)), Now);
        // An override lowered the budget after the job failed under one of 3: the line names what ran, not the new budget.
        var lowered = ExplainJobHandler.Explain(Data(Header(JobStatus.Failed, failureCount: 3, maxAttempts: 1)), Now);

        Assert.Equal("Failed after 3 attempts.", spent.Headline);
        Assert.Equal("Failed after 1 attempt.", single.Headline);
        Assert.Equal("Failed.", notRetried.Headline);
        Assert.Equal("Failed after 3 attempts.", lowered.Headline);
        // A recurring job's count is its firing's, so a slot at its budget says nothing of attempts.
        Assert.Equal(
            "Failed.",
            ExplainJobHandler.Explain(Data(Header(JobStatus.Failed, JobKind.Permanent, failureCount: 3, maxAttempts: 3)), Now).Headline
        );
    }

    [Fact]
    public void Ready_in_the_future_is_scheduled_and_ready_now_waits_for_a_worker()
    {
        var scheduled = ExplainJobHandler.Explain(Data(Header(JobStatus.Ready, nextRunAtUtc: Now.AddMinutes(5))), Now);
        Assert.Equal("Ready, scheduled to run in 5m.", scheduled.Headline);
        AssertMoves(scheduled, ("none", "no action needed - the job becomes claimable when its next run time arrives"));

        var idle = ExplainJobHandler.Explain(Data(Header(JobStatus.Ready, nextRunAtUtc: Now.AddMinutes(-1))), Now);
        Assert.Equal("Ready and eligible for claim.", idle.Headline);
        AssertMoves(idle, ("none", "ensure at least one live worker is running for namespace \"payments\""));
    }

    [Theory]
    [InlineData(59, "59s")]
    [InlineData(60, "1m")]
    [InlineData(3599, "59m")]
    [InlineData(3600, "1h")]
    [InlineData(9000, "2h 30m")]
    [InlineData(86_399, "23h 59m")]
    [InlineData(86_400, "1d")]
    [InlineData(90_000, "1d 1h")]
    [InlineData(172_800, "2d")]
    public void A_duration_reads_in_its_two_largest_units(int seconds, string expected)
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Ready, nextRunAtUtc: Now.AddSeconds(seconds))), Now);

        Assert.Equal($"Ready, scheduled to run in {expected}.", x.Headline);
    }

    [Fact]
    public void Suspended_names_the_worker_that_last_ran_it_by_its_ref()
    {
        var lastRef = new WorkerRef(new Guid("019826f0-0000-7000-8000-000000000022"));
        var signal = Checkpoint(CheckpointKind.Signal, "fraud-review", CheckpointStatus.Pending);

        var versioned = ExplainJobHandler.Explain(
            Data(
                Header(JobStatus.Suspended, lastExecutedByWorkerVersion: "payments-v42", lastExecutedByWorkerRef: lastRef),
                checkpoints: [signal]
            ),
            Now
        );
        var unversioned = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Suspended, lastExecutedByWorkerRef: lastRef), checkpoints: [signal]),
            Now
        );

        Assert.Equal($"{lastRef} (version payments-v42)", versioned.LastExecutedBy);
        Assert.Equal(lastRef.ToString(), unversioned.LastExecutedBy);
    }

    [Fact]
    public void Paused_offers_resume()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Paused, nextRunAtUtc: Now)), Now);
        Assert.Equal("Paused; it will not run until it is resumed.", x.Headline);
        AssertMoves(x, ("resume", "resume the job"), ("cancel", "cancel the job"));
    }

    [Fact]
    public void A_slot_with_a_firing_outstanding_says_restart_and_trigger_wait_for_it()
    {
        var firing = Checkpoint(CheckpointKind.Firing, "sys.firing", CheckpointStatus.Pending);

        var paused = ExplainJobHandler.Explain(Data(Header(JobStatus.Paused, JobKind.Permanent), checkpoints: [firing]), Now);
        var settled = ExplainJobHandler.Explain(
            Data(
                Header(JobStatus.Paused, JobKind.Permanent),
                checkpoints: [Checkpoint(CheckpointKind.Firing, "sys.firing", CheckpointStatus.Succeeded)]
            ),
            Now
        );
        // A per-occurrence root carries an envelope too, but restarts.
        var root = ExplainJobHandler.Explain(Data(Header(JobStatus.Ready), checkpoints: [firing]), Now);

        Assert.Contains("A firing is outstanding", paused.Headline);
        Assert.DoesNotContain("firing", settled.Headline);
        Assert.DoesNotContain("firing", root.Headline);
    }

    [Fact]
    public void Idle_points_at_the_schedules()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Idle)), Now);
        Assert.Equal("Idle between firings; its schedules decide the next one.", x.Headline);
        AssertMoves(
            x,
            ("none", "no action needed - the next due schedule admits a firing"),
            ("cancel", "cancel the job to stop its schedules firing it")
        );
    }

    [Fact]
    public void A_retired_definitions_idle_slot_points_at_the_deploy_that_declares_it()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Idle, JobKind.Permanent, definitionStatus: DefinitionStatus.Retired)), Now);
        Assert.Equal("Idle, and its definition is retired: nothing fires it until a deploy declares the definition again.", x.Headline);
        AssertMoves(x, ("none", "no action needed - that deploy resumes its schedules from then"));
    }

    [Fact]
    public void Steps_render_a_phrase_per_status()
    {
        var data = Data(
            Header(JobStatus.Suspended),
            steps:
            [
                new ExplainJobStepRow("reserve-stock", StepStatus.Succeeded, FailureMessage: null),
                new ExplainJobStepRow("charge-card", StepStatus.Pending, FailureMessage: null),
                new ExplainJobStepRow("ship", StepStatus.Failed, FailureMessage: "carrier down"),
                new ExplainJobStepRow("notify", StepStatus.Failed, FailureMessage: null),
                new ExplainJobStepRow("refund", StepStatus.Interrupted, FailureMessage: null),
            ]
        );

        var x = ExplainJobHandler.Explain(data, Now);

        const string Failed = "failed and runs at most once: no retry reruns it, but a restart does, so reconcile before restarting";
        Assert.Equal(
            [
                "succeeded and will not rerun",
                "has started and has no recorded success: a retry or a restart runs it again, unless its call says at most once, which interrupts it",
                $"{Failed}: carrier down",
                Failed,
                "was interrupted before its outcome was recorded; it may have run 0 or 1 times, and a restart does not run it again - reconcile externally",
            ],
            x.Steps.Select(s => s.Explanation)
        );
    }

    [Fact]
    public void Done_reports_success_and_keeps_durable_step_facts()
    {
        var data = Data(Header(JobStatus.Succeeded), steps: [new ExplainJobStepRow("reserve-stock", StepStatus.Succeeded, null)]);

        var x = ExplainJobHandler.Explain(data, Now);

        Assert.Equal("Succeeded.", x.Headline);
        var step = Assert.Single(x.Steps);
        Assert.Equal("reserve-stock", step.Name);
        Assert.Contains("will not rerun", step.Explanation);
    }

    [Fact]
    public void Cancelled_only_restarts_if_reversed()
    {
        var x = ExplainJobHandler.Explain(Data(Header(JobStatus.Cancelled)), Now);

        Assert.Equal("Cancelled.", x.Headline);
        AssertMoves(
            x,
            ("inspect-timeline", "inspect the timeline with 'jobs events'"),
            ("restart", "restart the job only if the cancellation should be reversed")
        );
    }

    [Fact]
    public void A_job_re_armed_after_a_failure_gives_that_failure_as_its_reason()
    {
        var ready = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Ready, failureCount: 1, nextRunAtUtc: Now.AddMinutes(1), latestReasonMessage: "503 from the carrier")),
            Now
        );
        // A permanent job whose firing spent its budget is back to Idle with the count it spent.
        var idle = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Idle, JobKind.Permanent, failureCount: 3, latestReason: "unhandled-exception")),
            Now
        );

        Assert.Equal("503 from the carrier", ready.Reason);
        Assert.Equal("unhandled-exception", idle.Reason);
    }

    // A Cancelled job's reason event is its cancel: the message, then its actor.
    [Theory]
    [InlineData("duplicate order", "alice", null, "duplicate order (by alice)")]
    [InlineData(null, "alice", null, "Cancelled by alice.")]
    [InlineData("Ancestor job cancelled.", null, "parent-cancelled", "Ancestor job cancelled.")]
    [InlineData(null, null, "deadline-exceeded", "deadline-exceeded")]
    [InlineData(null, null, null, null)]
    public void A_cancelled_job_gives_its_cancel_as_its_reason(string? message, string? actor, string? code, string? expected)
    {
        var x = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Cancelled, latestReasonMessage: message, latestReasonActor: actor, latestReason: code)),
            Now
        );

        Assert.Equal(expected, x.Reason);
    }

    // A failure the job has moved past says nothing about where it is now: a success, a wait, a pause, a running
    // attempt, or a restart that zeroed the count all came after it. A cancel has its own reason event.
    [Theory]
    [InlineData(JobStatus.Succeeded, 0)]
    [InlineData(JobStatus.Suspended, 1)]
    [InlineData(JobStatus.Paused, 1)]
    [InlineData(JobStatus.Executing, 1)]
    [InlineData(JobStatus.Blocked, 0)]
    [InlineData(JobStatus.Ready, 0)]
    [InlineData(JobStatus.Idle, 0)]
    public void A_failure_the_job_has_moved_past_is_no_reason(JobStatus status, int failureCount)
    {
        var x = ExplainJobHandler.Explain(
            Data(
                Header(status, failureCount: failureCount, latestReason: "unhandled-exception", latestReasonMessage: "503 from the carrier")
            ),
            Now
        );

        Assert.Null(x.Reason);
    }

    [Fact]
    public void A_blocked_job_names_the_job_ahead_its_status_and_how_to_explain_it()
    {
        var ahead = JobRef.New();

        var x = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Blocked, blockedBehindJobRef: ahead, blockedBehindStatus: JobStatus.Suspended)),
            Now
        );
        var gone = ExplainJobHandler.Explain(Data(Header(JobStatus.Blocked)), Now);

        Assert.Equal($"Blocked in its lane behind {ahead}, which is Suspended.", x.Headline);
        // The job ahead may be paused or waiting for a person, so nothing here says that no action is needed.
        Assert.StartsWith($"inspect the job ahead with 'jobs explain {ahead}'", x.NextActions[0].Description, StringComparison.Ordinal);
        Assert.DoesNotContain(x.NextActions, a => a.Kind == "none");
        Assert.Equal(JobStatus.Blocked.Description, gone.Headline);
    }

    [Fact]
    public void Status_meaning_decodes_the_code_description()
    {
        var x = ExplainJobHandler.Explain(
            Data(Header(JobStatus.Executing, leasedByWorkerId: 1, leaseExpiresAtUtc: Now.AddMinutes(1))),
            Now
        );
        Assert.Equal(JobStatus.Executing.Description, x.StatusMeaning);
    }
}
