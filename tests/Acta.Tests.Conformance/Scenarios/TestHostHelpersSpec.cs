using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

[ConformanceSpec(
    "testing.test-host-helpers",
    "The test host's fast-forward helpers make only the named job's wait due",
    Area = "Testing",
    Contract = "IActaTestHost makes a parked timer, bounded wait, or schedule due at once, admits a due schedule in one pass, and refuses a wait with no deadline."
)]
[Deploys(
    "add-numbers",
    "do-not-retry-argument",
    "job-handler-cancel",
    "job-handler-fail",
    "job-handler-pause",
    "job-parent-join-children",
    "job-parent-try-wait-child",
    "job-reschedule-delay",
    "job-sleep-basic",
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

    private Task<IActaTestHost> StartHostAsync(CancellationToken ct, IActaClock? clock = null) =>
        ActaTestHost.StartAsync(
            (j, schema) =>
            {
                Fixture.ApplyProvider(j, schema);
                j.OverrideNamespace<JobsOf<TestHostHelpersSpec>>(TestNamespace);
                j.OverrideNamespace<TestJobsManifest>(TestNamespace);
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
