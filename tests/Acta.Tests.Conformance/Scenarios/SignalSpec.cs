using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for durable signals: <c>ctx.WaitSignalAsync</c> suspends the Job on a Pending checkpoint and
/// <c>IJobs.RaiseSignalAsync</c> sets the checkpoint once (first raise wins) and releases a Suspended Job to Ready.
/// Unlike sleep, a signal wait lands real <c>Suspended</c> with no <c>NextRunAtUtc</c> - only a raise
/// re-arms it.
/// </summary>
[ConformanceSpec(
    "signals.wait-and-raise",
    "Wait suspends a job and a raise releases it last-writer-wins",
    Area = "Signals",
    Contract = "WaitSignalAsync suspends a job on a Pending checkpoint and RaiseSignalAsync sets it once, the first raise winning, releasing a Suspended job that waits on it."
)]
[Deploys("job-wait-signal", "job-wait-signal-then-reset", "job-wait-signal-twice", "job-wait-signal-typed")]
public sealed class SignalSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<SignalSpec>>
{
    private WakeupParkProbe _wakeup = null!;

    // The wake-on-raise fact runs the real loop: a long safety poll + no system recurring slots make a
    // pickup attributable to the raise's wakeup publish alone, and the probe reports when the loop has
    // parked in that sleep. The interval is minutes rather than seconds so the fact's own budget for
    // the released job to run can be generous and still finish nowhere near the poll. The
    // RunOnce-driven facts are unaffected by any of it.
    private static readonly TimeSpan SafetyPoll = TimeSpan.FromMinutes(5);

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        _wakeup = services.AddWakeupParkProbe();
        services.Configure<JobsOptions>(o =>
        {
            o.Advanced.RunSystemJobs = false;
            o.Advanced.SafetyPollInterval = SafetyPoll;
        });
    }

    [Fact(DisplayName = "Raise wakes an idle loop to run the released job")]
    public async Task Raise_signal_wakes_an_idle_loop_to_run_the_released_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Suspended, (await ReadJobAsync(enqueued.JobId, ct)).Status);

        // Start the loop on a namespace with no Ready rows: its first empty claim sees a null horizon
        // and commits to the full safety sleep. Waiting for the park rather than sleeping a fixed
        // warm-up is what makes the raise the only possible cause: a first claim still in flight would
        // have claimed the released row itself.
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = Runtime.RunLoopAsync(loopCts.Token);
        await _wakeup.Parked.WaitAsync(SpecWaits.Gate, ct);

        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Ready, raise.Status);

        var deadline = DateTime.UtcNow + SpecWaits.Gate;
        while (DateTime.UtcNow < deadline && (await ReadJobAsync(enqueued.JobId, ct)).Status != JobStatusCode.Succeeded)
        {
            await Task.Delay(50, ct);
        }

        await loopCts.CancelAsync();
        await loop;

        // The budget above cannot reach a fifth of the safety sleep the loop committed to, so the
        // poll cadence cannot have reached this job however long the wait actually took: only the
        // raise's wakeup publish can have interrupted that sleep. The status is the whole fact, so a
        // slow claim or read costs latency here and never a false failure.
        var final = (await ReadJobAsync(enqueued.JobId, ct)).Status;
        Assert.True(
            final == JobStatusCode.Succeeded,
            $"The released job was {final} when the loop stopped well inside its safety sleep: the raise did not wake the idle loop."
        );
    }

    [Fact(DisplayName = "Wait lands Suspended with a Pending checkpoint and no NextRunAtUtc")]
    public async Task Wait_before_signal_suspends_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Suspended, job.Status);
        Assert.Null(job.LeasedByWorkerId);
        Assert.Null(job.NextRunAtUtc);

        var sig = Assert.Single(await ReadSignalsAsync(enqueued.JobId, ct));
        Assert.Equal("go", sig.CheckpointName);
        Assert.Equal(CheckpointStatusCode.Pending, sig.Status);

        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, "ran.before", ct));
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
        Assert.Equal(1, await CountYieldedAsync(enqueued.JobId, "suspended", ct));
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobSuspended, ct));
    }

    [Fact(DisplayName = "Wait is idempotent while pending, not duplicating the checkpoint or consuming an attempt")]
    public async Task Wait_signal_is_idempotent_while_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        // Force a re-claim while still pending: the replayed wait must not duplicate the checkpoint or consume an attempt.
        await SetJobStatusReadyAsync(Db, enqueued.JobId, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var sig = Assert.Single(await ReadSignalsAsync(enqueued.JobId, ct));
        Assert.Equal(CheckpointStatusCode.Pending, sig.Status);
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
    }

    [Fact(DisplayName = "Raise sets the checkpoint and releases a Suspended job to Ready, then it completes")]
    public async Task Raise_signal_releases_suspended_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Ready, raise.Status);

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, job.Status);
        Assert.NotNull(job.NextRunAtUtc);
        Assert.Equal(CheckpointStatusCode.Set, (await ReadSignalsAsync(enqueued.JobId, ct)).Single().Status);
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobSignalRaised, ct));
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobResumed, ct));

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
    }

    [Fact(DisplayName = "A signal raised before the wait is observed without suspending the job")]
    public async Task Signal_raised_before_wait_is_observed()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);

        // Raise before the handler ever runs: the job is Ready, so the checkpoint is created Set and the status is unchanged.
        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Ready, raise.Status);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, "ran.after", ct));
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobSuspended, ct));
    }

    [Fact(DisplayName = "A typed signal round-trips its payload to the handler")]
    public async Task Typed_signal_round_trips_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-typed", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var decision = new ReviewDecision(true, "looks good");
        var raise = await Jobs.RaiseSignalAsync(enqueued, "review", decision, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(decision, await Jobs.GetResultAsync<ReviewDecision>(enqueued, ct));
    }

    [Fact(DisplayName = "A raised value the waiting type cannot read fails the job at once, naming the signal and the type")]
    public async Task Unreadable_signal_value_fails_the_job_at_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-typed", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "review", "not a decision", ct: ct)).Action);

        // Every attempt would read the same stored value, so the job fails on the first one instead of retrying.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Failed, job.Status);
        Assert.Equal(0, job.FailureCount);
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));
        Assert.StartsWith(
            "Signal 'review' has a value that cannot be deserialized into",
            failed.EventMessage ?? "",
            StringComparison.Ordinal
        );
    }

    [Fact(DisplayName = "A wait on a signal already set reads its value each time, and a later raise of another value is rejected")]
    public async Task Set_signal_is_read_not_consumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-twice", JobPayload.None), ct);
        await Jobs.RaiseSignalAsync(enqueued, "review", new ReviewDecision(true, "one"), ct: ct);

        // Both waits of the pass read the value that was set, and the job then waits on another name.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        var second = await Jobs.RaiseSignalAsync(enqueued, "review", new ReviewDecision(false, "two"), ct: ct);
        Assert.Equal((ControlAction.Rejected, JobStatusCode.Suspended), (second.Action, second.Status));

        await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        // A set signal keeps its first value: the replay's waits read what the first raise stored.
        Assert.Equal("one|one then one|one", await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(DisplayName = "A presence signal sets the checkpoint with a null payload")]
    public async Task Presence_signal_has_null_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct)).Action);

        var sig = Assert.Single(await ReadSignalsAsync(enqueued.JobId, ct));
        Assert.Equal(CheckpointStatusCode.Set, sig.Status);
        Assert.Equal(0, sig.ValueFormatId);
        Assert.Null(sig.Value);
    }

    [Fact(DisplayName = "A duplicate raise of another value is rejected, and the wait reads the first")]
    public async Task Duplicate_raise_is_first_writer_wins()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-typed", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.RaiseSignalAsync(enqueued, "review", new ReviewDecision(false, "first"), ct: ct)).Action
        );
        Assert.Equal(
            ControlAction.Rejected,
            (await Jobs.RaiseSignalAsync(enqueued, "review", new ReviewDecision(true, "second"), ct: ct)).Action
        );

        Assert.Equal(CheckpointStatusCode.Set, (await ReadSignalsAsync(enqueued.JobId, ct)).Single().Status);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(new ReviewDecision(false, "first"), await Jobs.GetResultAsync<ReviewDecision>(enqueued, ct));
    }

    [Fact(DisplayName = "Raise sets the checkpoint but does not reactivate a paused job")]
    public async Task Raise_signal_does_not_unpause_paused_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var pause = await Jobs.PauseAsync(enqueued, ct: ct);
        Assert.Equal(ControlAction.Applied, pause.Action);
        Assert.Equal(JobStatusCode.Paused, pause.Status);

        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Paused, raise.Status);

        Assert.Equal(JobStatusCode.Paused, (await ReadJobAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(CheckpointStatusCode.Set, (await ReadSignalsAsync(enqueued.JobId, ct)).Single().Status);
    }

    [Fact(DisplayName = "A raise of a name the job does not wait on is stored and leaves the job suspended")]
    public async Task Raise_of_another_name_does_not_wake_the_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var other = await Jobs.RaiseSignalAsync(enqueued, "other", JobPayload.None, ct: ct);

        // The signal is kept for a wait that may ask for it; the job has not run again.
        Assert.Equal(ControlAction.Applied, other.Action);
        Assert.Equal(JobStatusCode.Suspended, other.Status);
        var waiting = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Suspended, waiting.Status);
        Assert.Equal(1, waiting.JobState.ExecutionNumber);
        Assert.Contains(await ReadSignalsAsync(enqueued.JobId, ct), s =>
            s.CheckpointName == "other" && s.Status == CheckpointStatusCode.Set
        );

        // The name it waits on still releases it.
        Assert.Equal(JobStatusCode.Ready, (await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct)).Status);
    }

    [Fact(DisplayName = "A state reset on the way out of a suspending wait fails the attempt and keeps the checkpoint")]
    public async Task Reset_while_suspending_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal-then-reset", JobPayload.None), ct);

        // The reset would delete the checkpoint the job is about to wait on, and no raise could then release it.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, job.Status);
        Assert.Equal(1, job.FailureCount);
        Assert.Equal(CheckpointStatusCode.Pending, (await ReadSignalsAsync(enqueued.JobId, ct)).Single().Status);
        var failed = await ReadSingleEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains("ResetStateAsync", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(0, await CountEventsAsync(enqueued.JobId, EventCode.JobStateReset, ct));
    }

    [Fact(DisplayName = "Raise is rejected against a terminal job and writes no checkpoint")]
    public async Task Raise_signal_does_not_reactivate_terminal_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(enqueued, ct: ct)).Action);

        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Rejected, raise.Action);
        Assert.Equal(JobStatusCode.Cancelled, raise.Status);
        Assert.Empty(await ReadSignalsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "After the job finished, a raise repeating the kept value is already in state and any other raise is rejected")]
    public async Task A_repeat_raise_after_the_job_finished_is_already_in_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        // A caller retrying its own raise after the job finished hears that it counted, not that it was refused.
        var repeat = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.AlreadyInState, repeat.Action);
        Assert.Equal(JobStatusCode.Succeeded, repeat.Status);

        var other = JobPayload.Json(new ReviewDecision(true, "late"));
        Assert.Equal(ControlAction.Rejected, (await Jobs.RaiseSignalAsync(enqueued, "go", other, ct: ct)).Action);
        Assert.Equal(ControlAction.Rejected, (await Jobs.RaiseSignalAsync(enqueued, "never-raised", JobPayload.None, ct: ct)).Action);
        Assert.Equal(1, await CountEventsAsync(enqueued.JobId, EventCode.JobSignalRaised, ct));
    }

    [Fact(DisplayName = "Raise returns NotFound for an unknown job")]
    public async Task Raise_signal_returns_not_found_for_unknown_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var raise = await Jobs.RaiseSignalAsync(JobLookup.ById(long.MaxValue), "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.NotFound, raise.Action);
        Assert.Null(raise.Status);
    }

    private static Task SetJobStatusReadyAsync(IDbSession db, long jobId, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = @p_now WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Ready),
            ("@p_now", DateTime.UtcNow.AddMinutes(-1)),
            ("@p_id", jobId)
        );
}
