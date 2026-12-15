using System.Diagnostics;
using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// Unit pins for rate admission in <see cref="WorkerExecutor.ExecuteAsync"/>, driven by
/// <see cref="WorkerExecutorHarness"/>'s scripted meter: which bucket and which meter shape the runner
/// asks for, that an admitted job runs its handler, and that a denied one skips the handler, gives
/// back the concurrency slot it had just taken, and re-arms at exactly the reserved instant.
/// </summary>
public sealed class WorkerExecutorRateAdmissionTests
{
    private static readonly DateTime ReservedTurn = new(2026, 9, 19, 12, 0, 30, 250, DateTimeKind.Utc);

    /// <summary>A hang guard, not a measurement: only a runner that never gets a trial to judge reaches it.</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task No_declared_rate_asks_the_meter_for_nothing()
    {
        var harness = new WorkerExecutorHarness();

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Succeeded, outcome);
        Assert.Empty(harness.RateRequests);
    }

    [Fact]
    public async Task A_rate_with_no_key_meters_on_the_definition_name()
    {
        var harness = new WorkerExecutorHarness(rateLimit: "10/s");

        var outcome = await harness.RunAsync();

        var request = Assert.Single(harness.RateRequests);
        Assert.Equal(RunOnceStatus.Succeeded, outcome);
        Assert.True(harness.HandlerRan);
        Assert.Equal((1, "harness-job"), (request.NamespaceId, request.RateName));
        Assert.Equal(100, request.IntervalMilliseconds);
        Assert.Equal(10, request.Burst);
    }

    [Fact]
    public async Task A_declared_rate_name_names_the_meter_instead()
    {
        var harness = new WorkerExecutorHarness(rateLimit: "600/m", rateName: "stripe");

        await harness.RunAsync();

        // A per-minute rate meters with one second's worth of burst, not the whole minute's count.
        var request = Assert.Single(harness.RateRequests);
        Assert.Equal((1, "stripe"), (request.NamespaceId, request.RateName));
        Assert.Equal(100, request.IntervalMilliseconds);
        Assert.Equal(10, request.Burst);
    }

    [Fact]
    public async Task A_denied_rate_re_arms_at_the_reserved_instant_budget_neutral()
    {
        var harness = new WorkerExecutorHarness(rateLimit: "10/s", rateResumeAtUtc: ReservedTurn);

        var outcome = await harness.RunAsync();

        var completion = harness.Completion;
        Assert.Equal(RunOnceStatus.Bounced, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Equal(CompletionKind.Rescheduled, completion.Outcome);
        Assert.Equal(EventReason.RateLimited, completion.Reason);

        // The reserved turn verbatim, not a delay: the meter booked a place in its queue, so any
        // recomputation here would land the job somewhere other than where the bucket expects it.
        Assert.Equal(ReservedTurn, completion.RescheduleResumeAtUtc);
        Assert.Null(completion.RescheduleDelaySeconds);
        Assert.Null(completion.FailureCount);
    }

    [Fact]
    public async Task A_turn_inside_the_next_quarter_second_is_waited_out_in_process_and_then_taken()
    {
        // The meter books a turn 40ms away, inside the quarter-second horizon: the runner sleeps the
        // wait the meter measured, asks again, is admitted on the booked turn, and runs the handler
        // with no re-arm and no second claim.
        var harness = new WorkerExecutorHarness(
            concurrencyKey: "customer-1",
            concurrencyLimit: 4,
            rateLimit: "10/s",
            rateWaitMilliseconds: 40
        );

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Succeeded, outcome);
        Assert.True(harness.HandlerRan);
        Assert.Equal(2, harness.RateRequests.Count);
        Assert.Equal(CompletionKind.Succeeded, harness.Completion.Outcome);
        Assert.Null(harness.Completion.RescheduleResumeAtUtc);
        // The slot taken before the meter is kept through the wait and released after the handler.
        Assert.Single(harness.SlotRequests);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public async Task An_attempt_cancelled_during_the_wait_never_runs_its_handler()
    {
        // The attempt token is cancelled while the runner sleeps out a near turn (an operator cancel,
        // a stolen lease, the timeout): the sleep ends at once, the meter is not asked again, the
        // handler never runs, and the attempt settles through the cancellation path, not as a success.
        // Each trial is timed from its cancel, so the harness's own start-up never counts against the bound. The
        // fastest of up to five trials is judged: a runner that ends the wait at once does so on every trial, one
        // that sleeps the wait out takes the full 250ms on every trial. Every trial checks the rest.
        var bound = TimeSpan.FromMilliseconds(200);
        var fastest = TimeSpan.MaxValue;
        for (var trial = 0; trial < 5 && fastest >= bound; trial++)
        {
            var harness = new WorkerExecutorHarness(
                concurrencyKey: "customer-1",
                concurrencyLimit: 4,
                rateLimit: "10/s",
                rateWaitMilliseconds: ExecutionAdmission.RateTurnWaitMilliseconds,
                cancelAttemptDuringRateWait: true
            );

            await harness.RunAsync();

            var sinceCancel = Stopwatch.GetElapsedTime(Assert.NotNull(harness.AttemptCancelledAt));
            fastest = sinceCancel < fastest ? sinceCancel : fastest;
            Assert.False(harness.HandlerRan);
            Assert.Single(harness.RateRequests);
            Assert.Equal(
                (EventReason.AttemptAborted, "Attempt aborted: the lease or a held lock could no longer be guaranteed."),
                (harness.Completion.Reason, harness.Completion.EventMessage)
            );
            Assert.Equal(1, harness.SlotReleases);
        }

        Assert.True(fastest < bound, $"the cancelled wait was slept out on every trial, fastest {fastest}");
    }

    [Fact]
    public async Task A_worker_shutdown_during_the_wait_returns_the_slot_and_leaves_the_row_for_recovery()
    {
        // The worker token is cancelled while the runner sleeps out a near turn: the cancellation
        // propagates as it does for any attempt shutdown interrupts, no completion is written, but the
        // slot this process holds is released now rather than at lease expiry.
        var harness = new WorkerExecutorHarness(
            concurrencyKey: "customer-1",
            concurrencyLimit: 4,
            rateLimit: "10/s",
            rateWaitMilliseconds: 200,
            cancelWorkerDuringRateWait: true
        );

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.RunAsync());

        Assert.False(harness.HandlerRan);
        Assert.Single(harness.RateRequests);
        Assert.Empty(harness.Submitted);
        Assert.Equal(1, harness.SlotReleases);
        Assert.Equal(0, harness.Held);
    }

    [Fact]
    public async Task A_strict_deadline_that_passes_during_the_wait_cancels_before_the_handler()
    {
        // The deadline is still ahead at admission but passes during the wait: the re-arm path
        // would have rechecked it on the next attempt, so the in-process path rechecks it after the
        // wait, settles as deadline exceeded without a handler run, and returns the slot it held.
        // Only a trial whose meter was asked is judged: that proves the deadline was still ahead at admission and the
        // slot was taken, and the deadline, at most 200ms past the request, then passes during the 250ms wait. A
        // start-up slow enough to pass the deadline first leaves nothing to judge, so the trial runs again.
        var trials = Stopwatch.StartNew();
        WorkerExecutorHarness harness;
        RunOnceStatus outcome;
        do
        {
            Assert.True(trials.Elapsed < HangGuard, "no trial reached the meter before its deadline passed.");
            harness = new WorkerExecutorHarness(
                concurrencyKey: "customer-1",
                concurrencyLimit: 4,
                rateLimit: "10/s",
                rateWaitMilliseconds: ExecutionAdmission.RateTurnWaitMilliseconds,
                deadlineAtUtc: DateTime.UtcNow.AddMilliseconds(200)
            );
            outcome = await harness.RunAsync();
        } while (harness.RateRequests.Count == 0);

        Assert.Equal(RunOnceStatus.Cancelled, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Equal(CompletionKind.Cancelled, harness.Completion.Outcome);
        Assert.Equal(EventReason.DeadlineExceeded, harness.Completion.Reason);
        Assert.Equal("Job passed its deadline before execution started.", harness.Completion.EventMessage);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public void The_in_process_wait_is_a_quarter_second_and_inside_the_turn_validity_window()
    {
        // A turn farther than the wait goes back through the claim path and must still be valid when
        // the worker picks it up, so the wait can never exceed the second a turn stays honoured; and
        // it stays short, about the pickup latency, so executors are not held for metered backlogs.
        Assert.Equal(250, ExecutionAdmission.RateTurnWaitMilliseconds);
        Assert.True(ExecutionAdmission.RateTurnWaitMilliseconds <= 1000);
    }

    [Fact]
    public async Task A_denied_rate_gives_back_the_concurrency_slot_it_just_took()
    {
        // Both gates declared: the slot is taken first, so a rate denial must hand it straight back
        // rather than hold it for the whole wait.
        var harness = new WorkerExecutorHarness(
            concurrencyKey: "customer-1",
            concurrencyLimit: 4,
            rateLimit: "10/s",
            rateResumeAtUtc: ReservedTurn
        );

        await harness.RunAsync();

        Assert.Single(harness.SlotRequests);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public async Task A_booked_turn_gets_a_fixed_grace_that_no_worker_setting_moves()
    {
        // The turn is decoded as expiry minus grace, so a grace taken from the lease TTL would shift
        // every booked turn on a fleet-wide heartbeat change; the constant keeps old bookings valid.
        var harness = new WorkerExecutorHarness(rateLimit: "10/s");

        await harness.RunAsync();

        Assert.Equal(RuntimeJobContext.RateReservationGraceSeconds, Assert.Single(harness.RateRequests).GraceSeconds);
        Assert.Equal(900, RuntimeJobContext.RateReservationGraceSeconds);
    }

    [Fact]
    public async Task A_provider_error_on_the_reservation_bounces_and_gives_the_slot_back()
    {
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", concurrencyLimit: 4, rateLimit: "10/s", rateThrows: true);

        var outcome = await harness.RunAsync();

        // The meter could not answer, so the attempt bounces with the fixed delay rather than a
        // reserved instant, the slot it took goes back, and nothing is charged; a reservation the
        // meter may have booked without answering is honoured when the job returns.
        var completion = harness.Completion;
        Assert.Equal(RunOnceStatus.Bounced, outcome);
        Assert.False(harness.HandlerRan);
        Assert.Null(completion.Reason);
        Assert.Equal(new JobsOptions().ConcurrencyKeyBounceDelaySeconds, completion.RescheduleDelaySeconds);
        Assert.Null(completion.RescheduleResumeAtUtc);
        Assert.Null(completion.FailureCount);
        Assert.Equal(1, harness.SlotReleases);
    }

    [Fact]
    public async Task A_bounced_concurrency_slot_never_spends_a_rate_turn()
    {
        // The slot is the outer gate, so a job that cannot run must not move the meter: spending a
        // turn here would meter attempts that never execute.
        var harness = new WorkerExecutorHarness(concurrencyKey: "customer-1", slotGranted: false, rateLimit: "10/s");

        var outcome = await harness.RunAsync();

        Assert.Equal(RunOnceStatus.Bounced, outcome);
        Assert.Empty(harness.RateRequests);
        Assert.Equal(EventReason.ConcurrencyKeyHeld, harness.Completion.Reason);
    }
}
