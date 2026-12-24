using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The wake contract, no DB: <see cref="AsyncWakeSignal"/> auto-reset + single-slot latch
/// coalescing, <see cref="InProcessWakeup"/> channel fan-out (worker-namespace allocate-on-publish,
/// job-completion waiter-managed lifetime, all-worker-namespaces enumeration),
/// <see cref="WorkerClaimer.ComputeSleep"/> deadline math (floor, jitter, hard safety cap, drawn safety poll), the
/// <see cref="WorkerWakeupPublisher"/> never-breaks-the-caller guarantee, and the
/// <see cref="WorkerWakeupChannel"/> reserved-name rules.
/// </summary>
public sealed class WorkerWakeupTests
{
    private static readonly TimeSpan WaitGenerously = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WaitBriefly = TimeSpan.FromMilliseconds(50);
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task Set_before_wait_latches_and_satisfies_exactly_one_wait()
    {
        var signal = new AsyncWakeSignal();
        signal.Set();

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await signal.WaitAsync(WaitBriefly, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await signal.WaitAsync(WaitBriefly, None));
    }

    [Fact]
    public async Task Many_sets_between_waits_coalesce_onto_one_latch_slot()
    {
        var signal = new AsyncWakeSignal();
        signal.Set();
        signal.Set();
        signal.Set();

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await signal.WaitAsync(WaitBriefly, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await signal.WaitAsync(WaitBriefly, None));
    }

    [Fact]
    public async Task Set_completes_a_pending_wait_without_waiting_out_the_timeout()
    {
        var signal = new AsyncWakeSignal();
        var wait = signal.WaitAsync(WaitGenerously, None).AsTask();
        Assert.False(wait.IsCompleted);

        signal.Set();

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await wait.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task Wait_times_out_when_nothing_signals()
    {
        var signal = new AsyncWakeSignal();

        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await signal.WaitAsync(WaitBriefly, None));
    }

    [Fact]
    public async Task Wait_throws_on_cancellation()
    {
        var signal = new AsyncWakeSignal();
        using var cts = new CancellationTokenSource();
        var wait = signal.WaitAsync(WaitGenerously, cts.Token).AsTask();

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task The_claim_loop_and_the_schedule_admitter_wake_apart_and_both_hear_every_namespace()
    {
        // One auto-reset signal shared by the two handed each wake to one of them, and a lane's promoted member then
        // waited for the claim loop's safety poll: a hot lane ran about one job a second. Mirroring every namespace wake
        // to the admitter instead ran an admission pass per enqueue.
        var ct = TestContext.Current.CancellationToken;
        var wakeup = new InProcessWakeup();
        var claim = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitGenerously, None).AsTask();
        var admission = wakeup.WaitAsync(WorkerWakeupChannel.Admission("billing"), WaitBriefly, None).AsTask();
        await wakeup.WakeAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WorkerWakeupReason.WorkAvailable, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await claim.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await admission.WaitAsync(WaitGenerously, None));

        claim = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitBriefly, None).AsTask();
        admission = wakeup.WaitAsync(WorkerWakeupChannel.Admission("billing"), WaitGenerously, None).AsTask();
        await wakeup.WakeAsync(WorkerWakeupChannel.Admission("billing"), WorkerWakeupReason.WorkAvailable, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await admission.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await claim.WaitAsync(WaitGenerously, None));

        claim = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitGenerously, None).AsTask();
        admission = wakeup.WaitAsync(WorkerWakeupChannel.Admission("billing"), WaitGenerously, None).AsTask();
        await wakeup.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await claim.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await admission.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task Concurrent_job_waiters_never_orphan_an_entry_being_removed()
    {
        var ct = TestContext.Current.CancellationToken;
        var wakeup = new InProcessWakeup();
        var channel = WorkerWakeupChannel.JobCompletion(777);

        // Repeatedly overlap departing waiters (which retire and remove the entry) with arriving waiters and wakes:
        // a newly registered waiter must never attach to a retired entry and miss subsequent wakes.
        for (var round = 0; round < 200; round++)
        {
            using var cancelFirst = new CancellationTokenSource();
            var first = wakeup.WaitAsync(channel, WaitGenerously, cancelFirst.Token).AsTask();
            var cancelTask = Task.Run(() => cancelFirst.Cancel(), ct);
            var second = Task.Run(async () => await wakeup.WaitAsync(channel, TimeSpan.FromSeconds(5), ct), ct);
            await cancelTask;

            // Keep waking briefly until second has entered and observed a wake; an orphaned entry would time out.
            using var wakeStop = new CancellationTokenSource();
            var waker = Task.Run(
                async () =>
                {
                    while (!wakeStop.IsCancellationRequested)
                    {
                        wakeup.WakeJob(777);
                        await Task.Yield();
                    }
                },
                CancellationToken.None
            );

            try
            {
                var status = await second.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(WorkerWakeupWaitStatus.Signaled, status);
            }
            finally
            {
                await wakeStop.CancelAsync();
                await waker;
                try
                {
                    await first;
                }
                catch (OperationCanceledException)
                {
                    // Expected for the cancelled first waiter.
                }
            }
        }

        Assert.False(wakeup.HasJobWaiters);
    }

    [Fact]
    public async Task Namespace_wake_wakes_that_namespaces_waiter_only()
    {
        var wakeup = new InProcessWakeup();
        var billing = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitGenerously, None).AsTask();
        var shipping = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("shipping"), WaitBriefly, None).AsTask();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.WorkerNamespace("billing"),
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await billing.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await shipping.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task All_worker_namespaces_wake_reaches_a_waiter_per_known_namespace()
    {
        var wakeup = new InProcessWakeup();
        var billing = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitGenerously, None).AsTask();
        var shipping = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("shipping"), WaitGenerously, None).AsTask();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.AllWorkerNamespaces,
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await billing.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await shipping.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task All_worker_namespaces_wake_ahead_of_any_wait_is_lossy_by_contract()
    {
        var wakeup = new InProcessWakeup();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.AllWorkerNamespaces,
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            WorkerWakeupWaitStatus.TimedOut,
            await wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitBriefly, None)
        );
    }

    [Fact]
    public async Task Namespace_wake_ahead_of_the_first_wait_latches()
    {
        var wakeup = new InProcessWakeup();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.WorkerNamespace("billing"),
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(
            WorkerWakeupWaitStatus.Signaled,
            await wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitBriefly, None)
        );
    }

    [Fact]
    public async Task Job_completion_wake_reaches_a_pending_waiter()
    {
        var wakeup = new InProcessWakeup();
        var wait = wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitGenerously, None).AsTask();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.JobCompletion(42),
            WorkerWakeupReason.JobFinished,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await wait.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task A_finished_job_reaches_its_pending_waiter_through_the_publisher()
    {
        // The finalizer's wake, by job id, which formats no channel name.
        var wakeup = new InProcessWakeup();
        var wait = wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitGenerously, None).AsTask();

        await new WorkerWakeupPublisher(wakeup).WakeJobCompletionAsync(42, TestContext.Current.CancellationToken);

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await wait.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task A_jobs_entry_leaves_with_its_last_waiter_while_another_job_is_waited_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var wakeup = new InProcessWakeup();
        var atOnce = TimeSpan.FromMilliseconds(1);

        // A waiter on another job keeps job wakes looked up, so the wake below looks for job 42's entry.
        var other = wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(7), WaitGenerously, None).AsTask();
        var leaving = await Task.WhenAll(
            wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), atOnce, None).AsTask(),
            wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), atOnce, None).AsTask()
        );
        Assert.All(leaving, status => Assert.Equal(WorkerWakeupWaitStatus.TimedOut, status));

        // An entry that outlived both waiters would latch this wake and hand it to the next one.
        await wakeup.WakeAsync(WorkerWakeupChannel.JobCompletion(42), WorkerWakeupReason.JobFinished, ct);

        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), atOnce, None));
        await wakeup.WakeAsync(WorkerWakeupChannel.JobCompletion(7), WorkerWakeupReason.JobFinished, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await other.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task Job_completion_wake_without_a_waiter_does_not_latch()
    {
        var wakeup = new InProcessWakeup();

        // No allocate-on-publish for the unbounded job keyspace: a pre-wait wake is lost by
        // contract (the waiter's poll floor covers it) instead of leaking one entry per job.
        await wakeup.WakeAsync(
            WorkerWakeupChannel.JobCompletion(42),
            WorkerWakeupReason.JobFinished,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitBriefly, None));
    }

    [Fact]
    public async Task Job_completion_entry_is_removed_when_its_last_waiter_leaves()
    {
        var wakeup = new InProcessWakeup();

        // First wait times out and removes the entry; a wake after that finds nothing to latch on,
        // so a second wait times out too - proving the per-job entry does not outlive its waiters.
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitBriefly, None));
        await wakeup.WakeAsync(
            WorkerWakeupChannel.JobCompletion(42),
            WorkerWakeupReason.JobFinished,
            TestContext.Current.CancellationToken
        );
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitBriefly, None));
    }

    [Fact]
    public async Task All_worker_namespaces_wake_does_not_reach_job_completion_waiters()
    {
        var wakeup = new InProcessWakeup();
        var jobWait = wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(42), WaitBriefly, None).AsTask();
        var nsWait = wakeup.WaitAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WaitGenerously, None).AsTask();

        await wakeup.WakeAsync(
            WorkerWakeupChannel.AllWorkerNamespaces,
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await nsWait.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.TimedOut, await jobWait.WaitAsync(WaitGenerously, None));
    }

    [Fact]
    public async Task Multiple_concurrent_waiters_on_namespace_and_job_channels_all_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var wakeup = new InProcessWakeup();
        var nsChannel = WorkerWakeupChannel.WorkerNamespace("billing");
        var nsFirst = wakeup.WaitAsync(nsChannel, TimeSpan.MaxValue, None).AsTask();
        var nsSecond = wakeup.WaitAsync(nsChannel, WaitGenerously, None).AsTask();
        await wakeup.WakeAsync(nsChannel, WorkerWakeupReason.WorkAvailable, ct);
        await wakeup.WakeAsync(nsChannel, WorkerWakeupReason.WorkAvailable, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await nsFirst.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await nsSecond.WaitAsync(WaitGenerously, None));

        // A single job-completion wake must broadcast to every concurrent caller awaiting the same job.
        var jobChannel = WorkerWakeupChannel.JobCompletion(99);
        var jobFirst = wakeup.WaitAsync(jobChannel, WaitGenerously, None).AsTask();
        var jobSecond = wakeup.WaitAsync(jobChannel, WaitGenerously, None).AsTask();
        var jobThird = wakeup.WaitAsync(jobChannel, WaitGenerously, None).AsTask();
        wakeup.WakeJob(99);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await jobFirst.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await jobSecond.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await jobThird.WaitAsync(WaitGenerously, None));

        var jobChannel2 = WorkerWakeupChannel.JobCompletion(100);
        var asyncFirst = wakeup.WaitAsync(jobChannel2, WaitGenerously, None).AsTask();
        var asyncSecond = wakeup.WaitAsync(jobChannel2, WaitGenerously, None).AsTask();
        await wakeup.WakeAsync(jobChannel2, WorkerWakeupReason.JobFinished, ct);
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await asyncFirst.WaitAsync(WaitGenerously, None));
        Assert.Equal(WorkerWakeupWaitStatus.Signaled, await asyncSecond.WaitAsync(WaitGenerously, None));
    }

    private static readonly TimeSpan Safety = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Floor = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Jitter = TimeSpan.FromMilliseconds(100);
    private static readonly DateTime DbNow = new(2026, 6, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ComputeSleep_with_no_horizon_returns_the_safety_interval()
    {
        Assert.Equal(Safety, WorkerClaimer.ComputeSleep(null, Safety, Floor, Jitter));
    }

    [Fact]
    public void ComputeSleep_with_no_ready_rows_returns_the_safety_interval()
    {
        var horizon = new ClaimHorizon(DbNow, NextReadyAtUtc: null);

        Assert.Equal(Safety, WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter));
    }

    [Fact]
    public void ComputeSleep_with_a_due_horizon_returns_the_floor()
    {
        // Due rows existed but were locked away by another worker mid-claim - quick retry, not a
        // safety-interval sleep.
        var horizon = new ClaimHorizon(DbNow, DbNow.AddSeconds(-1));

        Assert.Equal(Floor, WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter));
    }

    [Fact]
    public void ComputeSleep_clamps_a_near_deadline_up_to_the_floor()
    {
        var horizon = new ClaimHorizon(DbNow, DbNow.AddMilliseconds(1));

        var sleep = WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter);

        Assert.InRange(sleep, Floor, Floor + Jitter);
    }

    [Fact]
    public void ComputeSleep_sleeps_until_the_deadline_plus_bounded_jitter()
    {
        var untilDue = TimeSpan.FromSeconds(3);
        var horizon = new ClaimHorizon(DbNow, DbNow + untilDue);

        var sleep = WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter);

        Assert.InRange(sleep, untilDue, untilDue + Jitter);
    }

    [Fact]
    public void ComputeSleep_without_jitter_is_exactly_the_deadline_delta()
    {
        var untilDue = TimeSpan.FromSeconds(3);
        var horizon = new ClaimHorizon(DbNow, DbNow + untilDue);

        Assert.Equal(untilDue, WorkerClaimer.ComputeSleep(horizon, Safety, Floor, TimeSpan.Zero));
    }

    [Fact]
    public void ComputeSleep_never_exceeds_the_safety_interval()
    {
        // The cap applies AFTER jitter: a deadline just inside the safety interval cannot be
        // jittered past it, so SafetyPollInterval stays the hard upper bound on idle sleep.
        var horizon = new ClaimHorizon(DbNow, DbNow + Safety - TimeSpan.FromMilliseconds(1));

        for (var i = 0; i < 50; i++)
        {
            Assert.True(WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter) <= Safety);
        }
    }

    [Fact]
    public void ComputeSleep_with_a_deadline_past_the_safety_interval_returns_the_safety_interval()
    {
        var horizon = new ClaimHorizon(DbNow, DbNow.AddHours(2));

        Assert.Equal(Safety, WorkerClaimer.ComputeSleep(horizon, Safety, Floor, Jitter));
    }

    private const int Draws = 500;

    public static TheoryData<string, DateTime?> NothingDueBeforeTheInterval =>
        new()
        {
            { "no Ready row", null },
            { "a row due as the interval ends", DbNow + Safety },
            { "a row due after the interval", DbNow.AddHours(2) },
        };

    [Theory]
    [MemberData(nameof(NothingDueBeforeTheInterval))]
    public void The_claim_loop_draws_an_idle_sleep_between_four_fifths_of_the_interval_and_the_whole_of_it(
        string found,
        DateTime? nextReady
    )
    {
        var sleeps = DrawIdleSleeps(new ClaimHorizon(DbNow, nextReady), Safety, Floor);

        Assert.All(sleeps, sleep => Assert.InRange(sleep, Safety * 0.8, Safety));
        // The draws reach both ends of the range: its lowest and its highest twentieth are hit.
        Assert.True(sleeps.Min() < Safety * 0.81, $"With {found}, the shortest of {Draws} sleeps was {sleeps.Min()}.");
        Assert.True(sleeps.Max() > Safety * 0.99, $"With {found}, the longest of {Draws} sleeps was {sleeps.Max()}.");
    }

    [Theory]
    [InlineData(50, 80)]
    [InlineData(90, 90)]
    public void At_the_lowest_interval_a_drawn_sleep_never_falls_below_the_floor(int floorMs, int shortestMs)
    {
        var lowest = TimeSpan.FromMilliseconds(100);

        var sleeps = DrawIdleSleeps(horizon: null, lowest, TimeSpan.FromMilliseconds(floorMs));

        Assert.All(sleeps, sleep => Assert.InRange(sleep, TimeSpan.FromMilliseconds(shortestMs), lowest));
    }

    [Theory]
    [InlineData(-1_000, 50, 50)]
    [InlineData(1, 50, 150)]
    [InlineData(3_000, 3_000, 3_100)]
    // Inside the drawn range: a sleep cut there would end before the job is due.
    [InlineData(9_950, 9_950, 10_000)]
    public void The_claim_loops_sleep_before_a_due_job_takes_nothing_off(int dueInMs, int shortestMs, int longestMs)
    {
        var sleeps = DrawIdleSleeps(new ClaimHorizon(DbNow, DbNow.AddMilliseconds(dueInMs)), Safety, Floor);

        Assert.All(sleeps, sleep => Assert.InRange(sleep, TimeSpan.FromMilliseconds(shortestMs), TimeSpan.FromMilliseconds(longestMs)));
    }

    private static TimeSpan[] DrawIdleSleeps(ClaimHorizon? horizon, TimeSpan safetyPoll, TimeSpan floor) =>
        [
            .. Enumerable
                .Range(0, Draws)
                .Select(_ => WorkerClaimer.ComputeSleep(horizon, safetyPoll, floor, Jitter, JobsOptions.SafetyPollJitter)),
        ];

    [Fact]
    public async Task A_throwing_transport_never_breaks_the_publishing_caller()
    {
        using var metrics = new ActaMetrics();
        var publisher = new WorkerWakeupPublisher(new ThrowingWakeup(), metrics: metrics);
        var captured = NewCapture();
        using (CreateListener(metrics, "acta.wakeup.publish.failures", captured))
        {
            await publisher.WakeAsync(
                WorkerWakeupChannel.WorkerNamespace("billing"),
                WorkerWakeupReason.WorkAvailable,
                TestContext.Current.CancellationToken
            );
        }

        var (Value, Tags) = Assert.Single(captured);
        Assert.Equal("billing", Tags["namespace"]);
        Assert.Equal("worker-namespace", Tags["channel"]);
        Assert.Equal("InvalidOperationException", Tags["exception_type"]);
    }

    [Fact]
    public async Task A_throwing_logger_never_breaks_the_publishing_caller()
    {
        var publisher = new WorkerWakeupPublisher(new ThrowingWakeup(), new ThrowingLogger());

        await publisher.WakeAsync(
            WorkerWakeupChannel.WorkerNamespace("billing"),
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );
    }

    [Fact]
    public async Task A_throwing_metric_listener_never_breaks_the_publishing_caller()
    {
        // A cancel awaits its wake after the cancel committed and before it walks the descendants.
        using var metrics = new ActaMetrics();
        var publisher = new WorkerWakeupPublisher(new ThrowingWakeup(), metrics: metrics);
        using var listener = new MeterListener
        {
            InstrumentPublished = (inst, l) =>
            {
                if (ReferenceEquals(inst.Meter, metrics.Meter))
                {
                    l.EnableMeasurementEvents(inst);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => throw new InvalidOperationException("listener down"));
        listener.Start();

        await publisher.WakeAsync(
            WorkerWakeupChannel.WorkerNamespace("billing"),
            WorkerWakeupReason.WorkAvailable,
            TestContext.Current.CancellationToken
        );
    }

    [Fact]
    public async Task A_cancelled_caller_token_never_breaks_the_publishing_caller()
    {
        // Every wake is published after its durable mutation committed; surfacing the caller's
        // cancellation here would report failure for an operation that already succeeded.
        var publisher = new WorkerWakeupPublisher(new CancellationHonoringWakeup());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await publisher.WakeAsync(WorkerWakeupChannel.WorkerNamespace("billing"), WorkerWakeupReason.WorkAvailable, cts.Token);
    }

    [Fact]
    public async Task Publisher_records_an_attempt_per_wake()
    {
        using var metrics = new ActaMetrics();
        var publisher = new WorkerWakeupPublisher(new InProcessWakeup(), metrics: metrics);
        var captured = NewCapture();
        using (CreateListener(metrics, "acta.wakeup.publish.attempts", captured))
        {
            await publisher.WakeAsync(
                WorkerWakeupChannel.AllWorkerNamespaces,
                WorkerWakeupReason.HorizonChanged,
                TestContext.Current.CancellationToken
            );
        }

        var (Value, Tags) = Assert.Single(captured);
        Assert.Equal("*", Tags["namespace"]);
        Assert.Equal("all-worker-namespaces", Tags["channel"]);
        Assert.Equal("horizon-changed", Tags["reason"]);
    }

    [Fact]
    public async Task Job_completion_wake_carries_no_namespace_tag()
    {
        using var metrics = new ActaMetrics();
        var publisher = new WorkerWakeupPublisher(new InProcessWakeup(), metrics: metrics);
        var captured = NewCapture();
        using (CreateListener(metrics, "acta.wakeup.publish.attempts", captured))
        {
            await publisher.WakeAsync(
                WorkerWakeupChannel.JobCompletion(42),
                WorkerWakeupReason.JobFinished,
                TestContext.Current.CancellationToken
            );
        }

        var (Value, Tags) = Assert.Single(captured);
        Assert.DoesNotContain("namespace", Tags.Keys);
        Assert.Equal("job-completion", Tags["channel"]);
        Assert.Equal("job-finished", Tags["reason"]);
    }

    [Fact]
    public void Channel_factories_enforce_the_reserved_and_canonical_names()
    {
        Assert.Throws<ArgumentException>(() => WorkerWakeupChannel.WorkerNamespace("*"));
        Assert.Throws<ArgumentException>(() => WorkerWakeupChannel.WorkerNamespace(" "));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkerWakeupChannel.JobCompletion(0));

        Assert.Equal("ns:billing", WorkerWakeupChannel.WorkerNamespace("billing").Name);
        Assert.Equal("job:42", WorkerWakeupChannel.JobCompletion(42).Name);
        Assert.Equal("*", WorkerWakeupChannel.AllWorkerNamespaces.Name);
        Assert.Equal("*", default(WorkerWakeupChannel).Name);
        Assert.Equal(WorkerWakeupChannelKind.AllWorkerNamespaces, default(WorkerWakeupChannel).Kind);

        Assert.True(WorkerWakeupChannel.WorkerNamespace("billing").AllocatesOnPublish);
        Assert.True(WorkerWakeupChannel.AllWorkerNamespaces.AllocatesOnPublish);
        Assert.False(WorkerWakeupChannel.JobCompletion(42).AllocatesOnPublish);
    }

    private sealed class CancellationHonoringWakeup : IWorkerWakeup
    {
        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            throw new InvalidOperationException("wait not used");
    }

    private sealed class ThrowingWakeup : IWorkerWakeup
    {
        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            throw new InvalidOperationException("transport down");

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            throw new InvalidOperationException("transport down");
    }

    private sealed class ThrowingLogger : ILogger<WorkerWakeupPublisher>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => throw new InvalidOperationException("log sink down");
    }

    private static List<(long Value, IReadOnlyDictionary<string, object?> Tags)> NewCapture() => [];

    // Captures every measurement the named instrument emits while the listener is alive, mirroring
    // ActaMetricsTests.Collect but disposable so an awaited act can run inside the capture window.
    // Scoped to THIS test's meter instance - parallel test classes share instrument names and tags,
    // so a name-filtered listener would cross-capture their measurements.
    private static readonly string?[] UnreadableChannelNames =
    [
        null,
        "",
        "ns:",
        "job:",
        "job:0",
        "job:-4",
        "job:x",
        "billing",
        "xns:billing",
        "ns",
    ];

    // The name is what a transport carries: each channel reads back from its own, and a transport drops any other text.
    [Fact]
    public void A_channel_reads_back_from_its_name_and_no_other_text_is_a_channel()
    {
        WorkerWakeupChannel[] channels =
        [
            WorkerWakeupChannel.AllWorkerNamespaces,
            WorkerWakeupChannel.WorkerNamespace("billing"),
            WorkerWakeupChannel.JobCompletion(42),
        ];

        Assert.All(channels, channel =>
        {
            Assert.True(WorkerWakeupChannel.TryParse(channel.Name, out var parsed));
            Assert.Equal(channel, parsed);
        });
        Assert.All(UnreadableChannelNames, name => Assert.False(WorkerWakeupChannel.TryParse(name, out _)));
    }

    private static MeterListener CreateListener(
        ActaMetrics metrics,
        string instrumentName,
        List<(long Value, IReadOnlyDictionary<string, object?> Tags)> captured
    )
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (inst, l) =>
            {
                if (ReferenceEquals(inst.Meter, metrics.Meter) && inst.Name == instrumentName)
                {
                    l.EnableMeasurementEvents(inst);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) => captured.Add((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)))
        );
        listener.Start();
        return listener;
    }
}
