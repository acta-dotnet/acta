using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

[ConformanceSpec(
    "testing.test-host-helpers",
    "The test host's helpers move only the job or schedule they name",
    Area = "Testing",
    Contract = "Each IActaTestHost helper that names a job or a schedule changes only that one, as the engine would leave it, and refuses one it cannot change."
)]
[Deploys(
    "add-numbers",
    "code-schedule-mixed",
    "deadline-strict-wait-probe",
    "do-not-retry-argument",
    "job-handler-cancel",
    "job-handler-fail",
    "job-handler-pause",
    "job-parent-join-children",
    "job-parent-try-wait-child",
    "job-reschedule-delay",
    "job-sleep-basic",
    "job-variable-versioning",
    "job-wait-signal-outcome",
    "job-wait-signal",
    "recurring-ping"
)]
public sealed class TestHostHelpersSpec : ActaTestBase<ConformanceFixture>
{
    private const int MaxTicks = 20;

    [Fact(DisplayName = "The timer helper makes the parked job due")]
    public async Task Timer_helper_makes_the_job_due()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        var sleep = await host.Jobs.EnqueueAsync(TestJobsManifest.JobSleepBasic(), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(sleep, ct));
        var timer = Assert.Single(await CheckpointsAsync(host, sleep.JobId, CheckpointKind.Timer, ct));
        Assert.Equal(("nap", CheckpointStatus.Pending), (timer.CheckpointName, timer.Status));

        // Every helper takes the job as IJobs does: the enqueue's handle, its ref, or a lookup.
        await host.ForceTimerDueAsync(sleep.JobRef, ct: ct);
        await AssertDueTogetherAsync(host, sleep, CheckpointKind.Timer, ct);
        await RunUntilAsync(host, sleep, JobStatus.Succeeded, ct);
        Assert.Equal(CheckpointStatus.Consumed, Assert.Single(await CheckpointsAsync(host, sleep.JobId, CheckpointKind.Timer, ct)).Status);
    }

    [Fact(DisplayName = "A helper given a ref no job carries throws instead of driving nothing")]
    public async Task A_ref_no_job_carries_throws()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        var missing = JobRef.New();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunOnceAsync(missing, ct));

        Assert.Equal($"Job {missing} does not exist; enqueue it before driving it.", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ForceJobDueAsync(missing, ct));
    }

    [Fact(DisplayName = "The wait-timeout helper expires a bounded wait and rejects an unbounded one")]
    public async Task Wait_timeout_helper_expires_a_bounded_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        var bounded = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignalOutcome(), ct: ct);
        Assert.NotNull((await RunUntilWaitingAsync(host, bounded, "go", ct)).DueAtUtc);

        await host.ForceWaitTimeoutDueAsync(bounded, "go", ct);
        await RunUntilAsync(host, bounded, JobStatus.Succeeded, ct);
        Assert.Equal(
            CheckpointStatus.Expired,
            Assert.Single(await CheckpointsAsync(host, bounded.JobId, CheckpointKind.Signal, ct)).Status
        );

        // An unbounded wait has no expiration to move, so the helper must say so rather than no-op into
        // a test that reads as passing.
        var unbounded = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignal(), ct: ct);
        await RunUntilWaitingAsync(host, unbounded, "go", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ForceWaitTimeoutDueAsync(unbounded, ct: ct));
    }

    [Fact(DisplayName = "A crash while a forced wait timeout resolves costs the job no attempt")]
    public async Task A_crash_while_a_forced_timeout_resolves_costs_no_attempt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        var ns = host.Services.GetRequiredService<WorkerRuntime>().RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(host.Services.GetRequiredService<IDbSession>(), ns, ct);

        var job = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignalOutcome(), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(job, ct));
        await host.ForceWaitTimeoutDueAsync(job, "go", ct);

        // The lost worker's last write expired the wait; its attempt never ended.
        var lost = await ChaosSpecHelpers.StrandExecutingAsync(host.Services, ns, worker, job.JobId, ct);
        var resolved = await host
            .Services.GetRequiredService<SignalsOperations>()
            .WaitJobSignalAsync(lost, CheckpointKind.Signal, "go", timeoutSeconds: null, dueAtUtc: null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, resolved.Outcome);
        await SpecWaits.RepeatUntilAsync(() => host.RunRecoveryOnceAsync(TestNamespace, ct), pass => pass.ReclaimedJobs > 0, ct);

        var reclaimed = (await host.Jobs.GetAsync(job, ct))!;
        Assert.Equal((JobStatus.Suspended, 0), (reclaimed.Status, reclaimed.FailureCount));
    }

    [Fact(DisplayName = "The wait-timeout helper expires a bounded child wait by its latch name")]
    public async Task Wait_timeout_helper_expires_a_child_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        var parent = await host.Jobs.EnqueueAsync(TestJobsManifest.JobParentTryWaitChild(new TryWaitChildStart("job-wait-signal")), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(parent, ct));

        // The helper reads the awaited checkpoint by kind, so a child latch stages exactly like a signal does;
        // its name is the framework-owned sys.child key rather than anything the handler chose.
        var latch = Assert.Single(await CheckpointsAsync(host, parent.JobId, CheckpointKind.Child, ct));
        Assert.NotNull(latch.DueAtUtc);

        await host.ForceWaitTimeoutDueAsync(parent, latch.CheckpointName, ct);
        await AssertDueTogetherAsync(host, parent, CheckpointKind.Child, ct);
        await RunUntilAsync(host, parent, JobStatus.Succeeded, ct);

        Assert.True((await host.Jobs.GetResultAsync<ChildWaitReport>(JobLookup.ById(parent.JobId), ct)).TimedOut);
        Assert.Equal(CheckpointStatus.Expired, Assert.Single(await CheckpointsAsync(host, parent.JobId, CheckpointKind.Child, ct)).Status);
    }

    [Fact(DisplayName = "The group wait-timeout helper expires a whole group and rejects a job without one")]
    public async Task Group_wait_timeout_helper_expires_a_group()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        var parent = await host.Jobs.EnqueueAsync(
            TestJobsManifest.JobParentJoinChildren(new ChildGroupStart(["job-wait-signal", "job-wait-signal"])),
            ct: ct
        );
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(parent, ct));

        // A group spends one stored deadline, so the helper takes no wait name; rewinding one latch by
        // hand would leave the deadline in the future and let the second member start over.
        await host.ForceGroupWaitTimeoutDueAsync(parent, ct);
        await AssertDueTogetherAsync(host, parent, CheckpointKind.Child, ct);
        await RunUntilAsync(host, parent, JobStatus.Succeeded, ct);

        var report = await host.Jobs.GetResultAsync<ChildGroupReport>(JobLookup.ById(parent.JobId), ct);
        Assert.True(report.TimedOut);
        Assert.All(report.Children, c => Assert.True(c.TimedOut));

        // A job that never armed a group wait stores no deadline, so the helper must say so rather than
        // no-op into a test that reads as passing.
        var single = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignal(), ct: ct);
        await RunUntilWaitingAsync(host, single, "go", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ForceGroupWaitTimeoutDueAsync(single, ct));
    }

    [Fact(DisplayName = "The age helper moves a job's creation, and the deadline that counts from it, and nothing else")]
    public async Task Age_helper_moves_the_creation_and_its_deadline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        var clock = host.Services.GetRequiredService<ClockOperations>();
        var age = TimeSpan.FromHours(1);

        // The job's deadline is a minute, which its first attempt is well within.
        var job = await host.Jobs.EnqueueAsync(TestJobsManifest.DeadlineStrictWaitProbe(), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(job, ct));
        var untouched = await UntouchedAsync(host, job, ct);

        var before = await clock.GetUtcNowAsync(ct);
        await host.ForceJobAgeAsync(job, age, ct);
        var after = await clock.GetUtcNowAsync(ct);

        // A stored instant is rounded to the millisecond.
        var created = (await host.Jobs.GetAsync(job, ct))!.CreatedAtUtc;
        Assert.InRange(created, (before - age).AddMilliseconds(-1), (after - age).AddMilliseconds(1));
        Assert.Equal(untouched, await UntouchedAsync(host, job, ct));

        await host.Jobs.RaiseSignalAsync(job, "go", ct);
        Assert.Equal(ActaRunStatus.Cancelled, await host.RunOnceAsync(job, ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.ForceJobAgeAsync(job, TimeSpan.FromHours(-1), ct));
    }

    [Fact(DisplayName = "A variable the helper sets is read by the next attempt, replaces one an attempt stored, and is removed by null")]
    public async Task Variable_helper_sets_replaces_and_removes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        // The job get-or-sets this variable, so one that is already there keeps its factory from running.
        var job = await host.Jobs.EnqueueAsync(TestJobsManifest.JobVariableVersioning(), ct: ct);
        await host.SetVariableAsync(job, "retry-count", 41, ct);
        Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(job, ct));
        var result = await host.Jobs.GetResultAsync<VariableVersioningResult>(job, ct);
        Assert.Equal((41, 0), (result.GetOrSetInsertedValue, result.FactoryCalls));

        // The finished job's own variable, by a name that canonicalizes to the one the attempt wrote.
        var stored = await VariableAsync(host, job, "fetch.status", ct);
        Assert.Equal(1, stored?.ExecutionNumber);
        var untouched = await UntouchedAsync(host, job, ct);
        await host.SetVariableAsync(job.JobRef, " Fetch.Status ", "packed", ct);

        var replaced = await VariableAsync(host, job, "fetch.status", ct);
        Assert.NotNull(replaced);
        Assert.Equal(stored!.Version + 1, replaced.Version);
        Assert.Equal((null, null, null), (replaced.ExecutionNumber, replaced.Status, replaced.DueAtUtc));
        Assert.Equal("packed", await host.Jobs.GetVariableOrDefaultAsync<string>(job, "fetch.status", ct));

        // A payload is stored as it is, as a handler's is, and not wrapped in another.
        await host.SetVariableAsync(job, "fetch.status", JobPayload.Json("exact"), ct);
        Assert.Equal("exact", await host.Jobs.GetVariableOrDefaultAsync<string>(job, "fetch.status", ct));

        await host.SetVariableAsync<string?>(job, "fetch.status", null, ct);
        Assert.Null(await VariableAsync(host, job, "fetch.status", ct));
        Assert.Equal(untouched, await UntouchedAsync(host, job, ct));
    }

    [Fact(DisplayName = "The variable helper refuses an executing job, a system name, and a value over the inline limit")]
    public async Task Variable_helper_refuses_what_no_handler_could_have_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);
        var ns = host.Services.GetRequiredService<WorkerRuntime>().RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(host.Services.GetRequiredService<IDbSession>(), ns, ct);
        var job = await host.Jobs.EnqueueAsync(TestJobsManifest.JobVariableVersioning(), ct: ct);

        await Assert.ThrowsAsync<ArgumentException>(() => host.SetVariableAsync(job, "sys.progress", 1, ct));
        await Assert.ThrowsAsync<PayloadTooLargeException>(() => host.SetVariableAsync(job, "note", new string('x', 1 << 20), ct));

        await ChaosSpecHelpers.StrandExecutingAsync(host.Services, ns, worker, job.JobId, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SetVariableAsync(job, "retry-count", 41, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.SetVariableAsync<int?>(job, "retry-count", null, ct));
        Assert.Empty(await CheckpointsAsync(host, job.JobId, CheckpointKind.Variable, ct));
    }

    /// <summary>
    /// The host runs no admitter, so a scheduled job's slot stays Idle until a test forces its schedule due and
    /// runs one admission pass; the pass is what moves the slot to Ready, and a run settles it back to Idle.
    /// </summary>
    [Fact(DisplayName = "The schedule helpers make a slot's schedule due and admit its firing")]
    public async Task Schedule_helpers_make_the_slot_due_and_admit_it()
    {
        var ct = TestContext.Current.CancellationToken;
        // The admitter's clock stands still, so only the forced schedule comes due: on the real clock, a five-minute
        // boundary inside the fact also admits the manifest's other schedules.
        await using var host = await StartHostAsync(ct, FakeClock.AtRealMinute());
        // The lookup canonicalizes like every schedule verb, so the name's casing does not matter.
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "Every-5-Minutes");
        var slot = (await host.Jobs.Schedules.GetAsync(lookup, ct))!.JobRef!.Value;

        Assert.Equal(JobStatus.Idle, (await host.Jobs.GetStatusAsync(slot, ct))?.Status);
        Assert.Equal(0, (await host.AdmitOnceAsync(TestNamespace, ct)).Admitted);

        await host.ForceScheduleDueAsync(lookup, ct);
        Assert.Equal(1, (await host.AdmitOnceAsync(TestNamespace, ct)).Admitted);
        Assert.Equal(JobStatus.Ready, (await host.Jobs.GetStatusAsync(slot, ct))?.Status);

        Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(slot, ct));
        var settled = (await host.Jobs.GetAsync(slot, ct))!;
        Assert.Equal((JobStatus.Idle, 1), (settled.Status, settled.ExecutionNumber));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.ForceScheduleDueAsync(new ScheduleLookup(TestNamespace, "recurring-ping", "no-such-schedule"), ct)
        );
    }

    [Fact(
        DisplayName = "The run-schedule helper fires the one schedule it names, whose handler reads it as what fired, and leaves the others due"
    )]
    public async Task Run_schedule_helper_fires_one_schedule_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct, FakeClock.AtRealMinute());
        var ping = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        // A second schedule of the same permanent job, and one of a job that takes a fresh root for each occurrence.
        var sibling = ping with { ScheduleName = Unique("hourly") };
        await host.Jobs.Schedules.UpsertAsync(sibling, new UpsertScheduleRequest(Expression: "1h"), ct);
        var perOccurrence = new ScheduleLookup(TestNamespace, "code-schedule-mixed", "from-attr");
        await host.ForceScheduleDueAsync(ping, ct);
        await host.ForceScheduleDueAsync(perOccurrence, ct);

        var fired = await host.RunScheduleOnceAsync(sibling, ct);

        Assert.Equal((JobKind.Permanent, JobStatus.Idle, 1), (fired.Kind, fired.Status, fired.ExecutionNumber));
        Assert.Equal([sibling.ScheduleName], Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace)));

        // The two left due are admitted by the next pass, and nothing else is.
        Assert.Equal(2, (await host.AdmitOnceAsync(TestNamespace, ct)).Admitted);
    }

    [Fact(DisplayName = "The run-schedule helper answers each occurrence's fresh root, after its one attempt")]
    public async Task Run_schedule_helper_answers_the_occurrences_root()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = FakeClock.AtRealMinute();
        await using var host = await StartHostAsync(ct, clock);
        var lookup = new ScheduleLookup(TestNamespace, "code-schedule-mixed", "from-attr");

        var first = await host.RunScheduleOnceAsync(lookup, ct);
        Assert.Equal((JobKind.Occurrence, JobStatus.Succeeded, 1), (first.Kind, first.Status, first.ExecutionNumber));

        // An occurrence is admitted once, by its instant, so the clock moves to the next.
        clock.AdvanceTo(clock.UtcNow.AddSeconds(1));
        var second = await host.RunScheduleOnceAsync(lookup, ct);
        Assert.Equal(JobStatus.Succeeded, second.Status);
        Assert.NotEqual(first.JobRef, second.JobRef);
    }

    [Fact(DisplayName = "The run-schedule helper refuses a schedule that admits nothing, and says how it stands")]
    public async Task Run_schedule_helper_refuses_a_schedule_that_admits_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct, FakeClock.AtRealMinute());
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        await host.Jobs.Schedules.PauseAsync(lookup, ct: ct);

        var paused = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunScheduleOnceAsync(lookup, ct));

        Assert.Contains("its status is Paused", paused.Message, StringComparison.Ordinal);
        Assert.Empty(RecurringPingHandler.TriggersFor(TestNamespace));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.RunScheduleOnceAsync(lookup with { ScheduleName = "no-such-schedule" }, ct)
        );
    }

    [Fact(DisplayName = "The run-schedule helper throws when it admitted a firing and no worker of the host could run it")]
    public async Task Run_schedule_helper_throws_when_the_firing_did_not_run()
    {
        var ct = TestContext.Current.CancellationToken;
        // One host deploys the schedule, and the one that fires it works another namespace.
        await (await StartHostAsync(ct)).DisposeAsync();
        await using var host = await StartHostAsync(ct, FakeClock.AtRealMinute(), workerNamespace: Unique("elsewhere"));
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");

        var unrun = await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunScheduleOnceAsync(lookup, ct));

        Assert.Contains("its handler did not run (NothingClaimed)", unrun.Message, StringComparison.Ordinal);
        Assert.Empty(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    [Fact(
        DisplayName = "ForceDueAsync rewinds delayed, retrying, rescheduled, sleeping, and bounded-waiting jobs and rejects unbounded waits"
    )]
    public async Task ForceDueAsync_rewinds_any_parked_due_instant_and_rejects_unbounded_waits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        // 1. Delayed Ready job -> NothingClaimed before ForceDueAsync, Succeeded after.
        var delayed = await host.Jobs.ScheduleAsync(TestJobsManifest.AddNumbers(new AddNumbers(2, 3)), TimeSpan.FromHours(1), ct: ct);
        Assert.Equal(ActaRunStatus.NothingClaimed, await host.RunOnceAsync(delayed, ct));
        await host.ForceDueAsync(delayed, ct);
        Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(delayed, ct));

        // 2. Durable sleep timer -> Suspended, ForceDueAsync, Succeeded.
        var sleep = await host.Jobs.EnqueueAsync(TestJobsManifest.JobSleepBasic(), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(sleep, ct));
        await host.ForceDueAsync(sleep, ct);
        await AssertDueTogetherAsync(host, sleep, CheckpointKind.Timer, ct);
        Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(sleep, ct));

        // 3. Bounded signal wait -> Suspended, ForceDueAsync, Succeeded (expired).
        var boundedSignal = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignalOutcome(), ct: ct);
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(boundedSignal, ct));
        await host.ForceDueAsync(boundedSignal, ct);
        await AssertDueTogetherAsync(host, boundedSignal, CheckpointKind.Signal, ct);
        await RunUntilAsync(host, boundedSignal, JobStatus.Succeeded, ct);
        Assert.Equal(
            CheckpointStatus.Expired,
            Assert.Single(await CheckpointsAsync(host, boundedSignal.JobId, CheckpointKind.Signal, ct)).Status
        );

        // 4. Single bounded child wait -> Suspended, ForceDueAsync, Succeeded (timed out).
        var boundedChild = await host.Jobs.EnqueueAsync(
            TestJobsManifest.JobParentTryWaitChild(new TryWaitChildStart("job-wait-signal")),
            ct: ct
        );
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(boundedChild, ct));
        await host.ForceDueAsync(boundedChild, ct);
        await RunUntilAsync(host, boundedChild, JobStatus.Succeeded, ct);
        Assert.True((await host.Jobs.GetResultAsync<ChildWaitReport>(JobLookup.ById(boundedChild.JobId), ct)).TimedOut);

        // 5. Bounded group child wait -> Suspended, ForceDueAsync, Succeeded (group timed out).
        var boundedGroup = await host.Jobs.EnqueueAsync(
            TestJobsManifest.JobParentJoinChildren(new ChildGroupStart(["job-wait-signal", "job-wait-signal"])),
            ct: ct
        );
        Assert.Equal(ActaRunStatus.Suspended, await host.RunOnceAsync(boundedGroup, ct));
        await host.ForceDueAsync(boundedGroup, ct);
        await AssertDueTogetherAsync(host, boundedGroup, CheckpointKind.Child, ct);
        await RunUntilAsync(host, boundedGroup, JobStatus.Succeeded, ct);
        Assert.True((await host.Jobs.GetResultAsync<ChildGroupReport>(JobLookup.ById(boundedGroup.JobId), ct)).TimedOut);

        // 6. Unbounded wait and missing ref both throw InvalidOperationException.
        var unbounded = await host.Jobs.EnqueueAsync(TestJobsManifest.JobWaitSignal(), ct: ct);
        await RunUntilWaitingAsync(host, unbounded, "go", ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ForceDueAsync(unbounded, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ForceDueAsync(JobRef.New(), ct));
    }

    [Fact(DisplayName = "RunOnceAsync reports distinct ActaRunStatus outcomes for cancel, fail, retry, pause, reschedule, and bounce")]
    public async Task RunOnceAsync_reports_distinct_ActaRunStatus_outcomes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartHostAsync(ct);

        var cancelled = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-cancel", JobPayload.None), ct);
        Assert.Equal(ActaRunStatus.Cancelled, await host.RunOnceAsync(cancelled, ct));

        var failed = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-fail", JobPayload.None), ct);
        Assert.Equal(ActaRunStatus.Failed, await host.RunOnceAsync(failed, ct));

        var paused = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-handler-pause", JobPayload.None), ct);
        Assert.Equal(ActaRunStatus.Paused, await host.RunOnceAsync(paused, ct));

        var rescheduled = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-reschedule-delay", JobPayload.None), ct);
        Assert.Equal(ActaRunStatus.Rescheduled, await host.RunOnceAsync(rescheduled, ct));

        var retrying = await host.Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "do-not-retry-argument", JobPayload.None), ct);
        Assert.Equal(ActaRunStatus.Retrying, await host.RunOnceAsync(retrying, ct));

        var nsId = host.Services.GetRequiredService<WorkerRuntime>().RegisteredNamespaceIds[TestNamespace];
        var locks = host.Services.GetRequiredService<LocksOperations>();
        var key = Unique("host-bounce");
        var held = (await locks.AcquireLockSlotAsync(nsId, key, limit: 1, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token;
        Assert.NotNull(held);
        try
        {
            var bounced = await host.Jobs.EnqueueAsync(TestJobsManifest.AddNumbers(new AddNumbers(1, 2)), b => b.ConcurrencyKey(key), ct);
            Assert.Equal(ActaRunStatus.Bounced, await host.RunOnceAsync(bounced, ct));
            await locks.ReleaseLockAsync(nsId, held.Value, ct);
            await host.ForceDueAsync(bounced, ct);
            Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(bounced, ct));
        }
        finally
        {
            await locks.ReleaseLockAsync(nsId, held.Value, ct);
        }
    }

    private static async Task RunUntilAsync(IActaTestHost host, EnqueueJobResponse job, JobStatus expected, CancellationToken ct)
    {
        for (var tick = 0; tick < MaxTicks; tick++)
        {
            if ((await host.Jobs.GetStatusAsync(JobLookup.ById(job.JobId), ct))?.Status == expected)
            {
                return;
            }
            await host.RunOnceAsync(job, ct);
        }
        Assert.Equal(expected, (await host.Jobs.GetStatusAsync(JobLookup.ById(job.JobId), ct))?.Status);
    }

    private static async Task<CheckpointEntity> RunUntilWaitingAsync(
        IActaTestHost host,
        EnqueueJobResponse job,
        string signal,
        CancellationToken ct
    )
    {
        for (var tick = 0; ; tick++)
        {
            var waiting = (await CheckpointsAsync(host, job.JobId, CheckpointKind.Signal, ct)).SingleOrDefault(c =>
                c.CheckpointName == signal
            );
            if (waiting is { Status: CheckpointStatus.Pending } || tick == MaxTicks)
            {
                Assert.True(waiting is { Status: CheckpointStatus.Pending }, $"Job {job.JobId} never waited for signal '{signal}'.");
                return waiting;
            }
            await host.RunOnceAsync(job, ct);
        }
    }

    /// <summary>
    /// A suspend writes one due instant to the job and its checkpoint, a timer's too: recovery and resume know the signal
    /// or child wait a job is parked on by the two being equal.
    /// </summary>
    private static async Task AssertDueTogetherAsync(IActaTestHost host, EnqueueJobResponse job, CheckpointKind kind, CancellationToken ct)
    {
        var due = (await host.Jobs.GetAsync(job, ct))!.NextRunAtUtc;
        Assert.NotNull(due);
        Assert.Equal(due, Assert.Single((await CheckpointsAsync(host, job.JobId, kind, ct)).Select(c => c.DueAtUtc).Distinct()));
    }

    private static async Task<CheckpointEntity?> VariableAsync(
        IActaTestHost host,
        EnqueueJobResponse job,
        string name,
        CancellationToken ct
    ) => (await CheckpointsAsync(host, job.JobId, CheckpointKind.Variable, ct)).SingleOrDefault(c => c.CheckpointName == name);

    /// <summary>What a helper that moves one fact of a job leaves alone: the job's state row, and its events.</summary>
    private static async Task<(
        JobStatus,
        long Version,
        DateTime ModifiedAtUtc,
        DateTime? DueAtUtc,
        DateTime? RetentionUntilUtc,
        int Events
    )> UntouchedAsync(IActaTestHost host, EnqueueJobResponse job, CancellationToken ct)
    {
        var db = host.Services.GetRequiredService<IDbSession>();
        var state = Assert.Single(await db.From<JobStateEntity>().Where(r => r.Id == job.JobId).ToListAsync(ct));
        var events = await db.From<EventEntity>().Where(e => e.EntityCode == EntityKind.Job && e.EntityId == job.JobId).CountAsync(ct);
        return (state.Status, state.Version, state.ModifiedAtUtc, state.NextRunAtUtc, state.RetentionUntilUtc, events);
    }

    private static async Task<IReadOnlyList<CheckpointEntity>> CheckpointsAsync(
        IActaTestHost host,
        long jobId,
        CheckpointKind kind,
        CancellationToken ct
    ) =>
        await host
            .Services.GetRequiredService<IDbSession>()
            .From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == kind)
            .ToListAsync(ct);

    private Task<IActaTestHost> StartHostAsync(CancellationToken ct, IActaClock? clock = null, string? workerNamespace = null) =>
        ActaTestHost.StartAsync(
            (j, schema) =>
            {
                Fixture.ApplyProvider(j, schema);
                j.OverrideNamespace<JobsOf<TestHostHelpersSpec>>(workerNamespace ?? TestNamespace);
                j.OverrideNamespace<TestJobsManifest>(workerNamespace ?? TestNamespace);
                j.AddWorker<JobsOf<TestHostHelpersSpec>>(w =>
                {
                    w.OwnerTeam = "test";
                    w.Description = GetType().FullName;
                });
            },
            new ActaTestHostOptions
            {
                Schema = Schema.SchemaName,
                ConfigureServices = services =>
                {
                    services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
                    if (clock is not null)
                    {
                        services.AddSingleton(clock);
                    }
                },
            },
            ct
        );
}
