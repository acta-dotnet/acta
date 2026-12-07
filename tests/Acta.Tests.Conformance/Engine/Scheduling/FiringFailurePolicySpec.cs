using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Scheduling;

/// <summary>Throws on every attempt, so every firing fails for good at MaxAttempts = 1.</summary>
internal static class FailingPingHandler
{
    public static Task Run(JobContext ctx, CancellationToken ct) => throw new InvalidOperationException("the firing fails");
}

/// <summary>Throws what no retry can change, on a definition with attempts to spare.</summary>
internal static class UnsupportedPingHandler
{
    public static Task Run(JobContext ctx, CancellationToken ct) => throw new NotSupportedException("the firing cannot run");
}

/// <summary>Ends its own job with ctx.FailAsync, the handler's verdict on the job rather than a firing that failed.</summary>
internal static class SelfFailingPingHandler
{
    public static Task Run(JobContext ctx, CancellationToken ct) => ctx.FailAsync("the handler gave up");
}

/// <summary>Scheduled definitions that always fail: one under each firing failure policy, one that fails without a retry, and one whose handler fails its own job.</summary>
public sealed class FiringFailurePolicyManifest : IJobManifest
{
    public const string PausingJobName = "policy-pause";
    public const string ContinuingJobName = "policy-continue";
    public const string NonRetryableJobName = "policy-non-retryable";
    public const string SelfFailingJobName = "policy-handler-fail";
    public const string PerOccurrenceBatchJobName = "policy-per-occurrence-batch";
    public const string ScheduleName = "every-5-minutes";

    public static JobDescriptorManifest Descriptors { get; } =
        new(
            "default",
            [
                Descriptor(PausingJobName, FiringFailurePolicyCode.Pause),
                Descriptor(ContinuingJobName, FiringFailurePolicyCode.Continue),
                Descriptor(NonRetryableJobName, FiringFailurePolicyCode.Continue) with
                {
                    HandlerType = typeof(UnsupportedPingHandler),
                    MaxAttempts = 3,
                    Invoker = static async (_, _, ctx, ct) =>
                    {
                        await UnsupportedPingHandler.Run(ctx, ct);
                        return new JobHandlerOutput(false, null);
                    },
                },
                Descriptor(SelfFailingJobName, FiringFailurePolicyCode.Pause) with
                {
                    HandlerType = typeof(SelfFailingPingHandler),
                    Invoker = static async (_, _, ctx, ct) =>
                    {
                        await SelfFailingPingHandler.Run(ctx, ct);
                        return new JobHandlerOutput(false, null);
                    },
                },
                PerOccurrenceManifest.Descriptor(PerOccurrenceBatchJobName, 2, ScheduleFullBehaviorCode.Wait, fails: true),
            ]
        );

    private static JobDescriptor Descriptor(string jobName, FiringFailurePolicyCode policy) =>
        new(
            JobName: jobName,
            HandlerType: typeof(FailingPingHandler),
            MethodName: nameof(FailingPingHandler.Run),
            InputType: typeof(NoInput),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: policy,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: static async (_, _, ctx, ct) =>
            {
                await FailingPingHandler.Run(ctx, ct);
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: static (_, _) => new NoInput(),
            SerializeResult: null
        )
        {
            Schedules =
            [
                new ScheduleDescriptor(
                    JobName: jobName,
                    ScheduleName: ScheduleName,
                    Expression: "*/5 * * * *",
                    TimeZoneId: null,
                    MisfireStrategy: MisfireStrategyCode.Skip,
                    ExpressionKind: ScheduleExpressionKindCode.Cron,
                    Description: null,
                    Environments: []
                ),
            ],
            CreateDefaultInput = static () => new NoInput(),
            SerializeInput = null,
        };
}

/// <summary>
/// What a firing that failed for good does to its definition's schedules: under Pause every active schedule
/// is paused with the reason, on the completion that spent the budget and on the reclaim that did, and admits nothing
/// until an operator resumes it; under Continue, the default, the schedules stay scheduled and the next occurrence fires.
/// </summary>
[ConformanceSpec(
    "schedule.firing-failure-policy",
    "A firing that fails for good pauses the schedules under Pause, or not",
    Area = "Scheduling",
    Contract = "A spent firing budget pauses a Pause definition's active schedules with the reason, on completion or reclaim, and leaves a Continue one scheduled."
)]
public sealed class FiringFailurePolicySpec : ActaRuntimeTestBase<ConformanceFixture, FiringFailurePolicyManifest>
{
    private const int LeaseTtlSeconds = 30;

    // Live schedule cursors are this spec's subject; the harness default would park them.
    protected override bool ParkScheduleSlots => false;

    private FakeClock Clock { get; set; } = null!;

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    private ISchedules Schedules => Services.GetRequiredService<IJobs>().Schedules;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        Clock = FakeClock.AtRealMinute();
        services.AddSingleton<IActaClock>(Clock);
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(
        DisplayName = "Under Pause the failed firing pauses the schedule with the reason, and a resume puts it back in front of the admitter"
    )]
    public async Task A_failed_firing_pauses_the_schedules_under_pause_scheduling()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.PausingJobName, ct);
        var occurrence = await CursorAsync(slotId, ct);

        await AdmitAtAsync(slotId, occurrence, ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));

        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatusCode.Idle, slot.Status);
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(ScheduleStatusCode.Paused, schedule.Status);
        Assert.Null(schedule.PausedUntilUtc);
        Assert.Equal("Paused by the firing failure policy: the last firing failed for good.", schedule.PauseMessage);
        Assert.Null(schedule.NextEvaluationAtUtc);
        var paused = await ReadSingleEventAsync(slotId, EventCode.SchedulePaused, ct);
        Assert.Equal("firing-failed", EventDetail(paused, "reason"));
        Assert.Equal(FiringFailurePolicyManifest.ScheduleName, EventDetail(paused, "schedule"));

        // Paused, the schedule admits nothing at its next occurrence; resumed, it is the admitter's again.
        Clock.AdvanceTo(occurrence.AddMinutes(5));
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);

        var lookup = new ScheduleLookup(
            TestNamespace,
            FiringFailurePolicyManifest.PausingJobName,
            FiringFailurePolicyManifest.ScheduleName
        );
        Assert.Equal(ControlAction.Applied, (await Schedules.ResumeAsync(lookup, ct: ct)).Action);
        Assert.Null(Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).PauseMessage);
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
    }

    [Fact(DisplayName = "Under Continue the failed firing leaves the schedule scheduled, and the next occurrence fires")]
    public async Task A_failed_firing_leaves_the_schedules_scheduled_under_continue()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.ContinuingJobName, ct);
        var occurrence = await CursorAsync(slotId, ct);

        await AdmitAtAsync(slotId, occurrence, ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));

        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(ScheduleStatusCode.Active, schedule.Status);
        Assert.Equal(occurrence.AddMinutes(5), schedule.NextEvaluationAtUtc);
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));

        await AdmitAtAsync(slotId, occurrence.AddMinutes(5), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Equal(2, (await ReadJobAsync(slotId, ct)).ExecutionNumber);
    }

    [Fact(DisplayName = "An exception no retry can change fails the firing at once and leaves the permanent job for its next occurrence")]
    public async Task A_non_retryable_failure_fails_the_firing_not_the_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.NonRetryableJobName, ct);
        var occurrence = await CursorAsync(slotId, ct);

        // Three attempts are allowed and one is made: a retry would throw the same thing.
        await AdmitAtAsync(slotId, occurrence, ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));

        // A slot left Failed would hold every later occurrence until an operator restarted it.
        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatusCode.Idle, slot.Status);
        Assert.Equal(1, slot.ExecutionNumber);
        var failed = await ReadSingleEventAsync(slotId, EventCode.JobExecutionFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));

        await AdmitAtAsync(slotId, occurrence.AddMinutes(5), ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Equal(2, (await ReadJobAsync(slotId, ct)).ExecutionNumber);
    }

    [Fact(DisplayName = "A handler's own fail lands the permanent job Failed and pauses no schedule, even under Pause")]
    public async Task A_handlers_own_fail_stops_the_job_and_pauses_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.SelfFailingJobName, ct);
        var occurrence = await CursorAsync(slotId, ct);

        await AdmitAtAsync(slotId, occurrence, ct);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));

        // The handler ended the job, which is its verdict on the job and not a firing that failed: the job stops until an
        // operator restarts it, and the policy, which answers a failed firing, pauses nothing.
        Assert.Equal(JobStatusCode.Failed, (await ReadJobAsync(slotId, ct)).Status);
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(ScheduleStatusCode.Active, schedule.Status);
        Assert.Null(schedule.PauseMessage);
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));
    }

    [Fact(DisplayName = "A lost attempt that spends the budget applies the policy on reclaim as a completion would")]
    public async Task A_reclaim_that_spends_the_budget_applies_the_policy()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.PausingJobName, ct);

        await AdmitAtAsync(slotId, await CursorAsync(slotId, ct), ct);
        await LoseTheAttemptAsync(slotId, workerId, ns, ct);

        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(ScheduleStatusCode.Paused, schedule.Status);
        Assert.Equal("Paused by the firing failure policy: the last firing failed for good.", schedule.PauseMessage);
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));
    }

    [Theory(DisplayName = "The policy's pause is recorded below Audit, on a completion and on a reclaim")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_policy_pause_is_recorded_below_audit(bool lostAttempt)
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, FiringFailurePolicyManifest.PausingJobName, ct);
        await JobStateStaging.SetEventRecordingAsync(Db, slotId, EventRecordingCode.Failures, ct);
        await AdmitAtAsync(slotId, await CursorAsync(slotId, ct), ct);

        if (lostAttempt)
        {
            await LoseTheAttemptAsync(slotId, await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct), ns, ct);
        }
        else
        {
            Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(slotId, ct));
        }

        // The engine stopped every schedule of the definition: that is recorded whatever the level, as an operator's
        // pause of one is. The admission before it is a per-occurrence decision and stays at Audit.
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.ScheduleAdmitted, ct));
    }

    [Fact(DisplayName = "Two charged roots failing in one completion batch settle both and pause the schedule once")]
    public async Task Two_charged_roots_failing_in_one_batch_pause_the_schedule_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var (schedule, state) = await ScheduleAsync(FiringFailurePolicyManifest.PerOccurrenceBatchJobName, ct);
        var versionBefore = schedule.Version;
        var occurrence = state.NextOccurrenceAtUtc!.Value;
        Clock.AdvanceTo(occurrence);
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
        Clock.AdvanceTo(occurrence.AddMinutes(5));
        await Runtime.AdmitOnceAsync(TestNamespace, ct);

        List<JobEntity> roots = [.. (await Db.From<JobEntity>().Where(j => j.ScheduleId == schedule.Id).ToListAsync(ct)).InStampOrder()];
        Assert.Equal(2, roots.Count);

        var claimed = new List<ClaimedJob>();
        foreach (var root in roots)
        {
            claimed.Add(Assert.Single(await Execution.ClaimJobAsync(ns, workerId, LeaseTtlSeconds, root.Id, ct)));
        }

        var completions = claimed.Select(job => CompletionTestOps.Landing(job, succeeded: false)).ToArray();
        var results = (await Execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(workerId, completions), ct)).Rows;
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal(CompleteExecutionsAction.Completed, r.Action));

        foreach (var root in roots)
        {
            Assert.Equal(JobStatusCode.Failed, (await ReadJobAsync(root.Id, ct)).Status);
            var envelope = await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == root.Id && c.Kind == CheckpointKindCode.Firing)
                .SingleOrDefaultAsync(ct);
            Assert.NotNull(envelope);
            Assert.Equal(CheckpointStatusCode.Failed, envelope.Status);
        }

        (schedule, state) = await ScheduleAsync(FiringFailurePolicyManifest.PerOccurrenceBatchJobName, ct);
        Assert.Equal(0, state.OutstandingCount);
        Assert.Equal(ScheduleStatusCode.Paused, schedule.Status);
        Assert.Equal(versionBefore + 1, schedule.Version);
        var paused = await Db.From<EventEntity>()
            .Where(e => e.NamespaceId == ns && e.EventCode == EventCode.SchedulePaused)
            .ToListAsync(ct);
        Assert.Single(paused, e => e.DefinitionId == schedule.DefinitionId);
        await ScheduleTestOps.AssertChargeIsPendingEnvelopesAsync(Db, schedule.Id, ct);
    }

    [Theory(
        DisplayName = "Under Pause on a PerOccurrence definition, one tenant's failing dynamic schedule pauses only that tenant's schedule"
    )]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Per_occurrence_pause_policy_isolates_tenant_schedules(bool lostAttempt)
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var tenants = Services.GetRequiredService<IJobs>().Tenants;

        var acme = Unique("acme");
        var globex = Unique("globex");
        var acmeId = (await tenants.RegisterAsync(acme, ct: ct)).TenantId;
        await tenants.RegisterAsync(globex, ct: ct);

        var acmeLookup = new ScheduleLookup(TestNamespace, FiringFailurePolicyManifest.PerOccurrenceBatchJobName, "acme-sched");
        var globexLookup = new ScheduleLookup(TestNamespace, FiringFailurePolicyManifest.PerOccurrenceBatchJobName, "globex-sched");
        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    acmeLookup,
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: acme, MaxOutstanding: 2),
                    ct
                )
            ).Action
        );
        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    globexLookup,
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: globex, MaxOutstanding: 2),
                    ct
                )
            ).Action
        );

        var acmeSchedule = (await Schedules.GetAsync(acmeLookup, ct))!;
        var globexSchedule = (await Schedules.GetAsync(globexLookup, ct))!;

        var trig = await Schedules.TriggerAsync(acmeLookup, ct: ct);
        Assert.Equal(ControlAction.Applied, trig.Action);
        var acmeRoot = await Db.From<JobEntity>().Where(j => j.JobRef == trig.JobRef!.Value.Value).SingleOrDefaultAsync(ct);
        Assert.NotNull(acmeRoot);

        if (lostAttempt)
        {
            await LoseTheAttemptAsync(acmeRoot.Id, workerId, ns, ct);
        }
        else
        {
            Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(acmeRoot.Id, ct));
        }

        // Only acme's schedule paused; globex's dynamic schedule and the declared sibling schedule stay Active.
        var acmeAfter = await Db.From<ScheduleEntity>().Where(s => s.Id == acmeSchedule.ScheduleId).SingleOrDefaultAsync(ct);
        var acmeStateAfter = await Db.From<ScheduleStateEntity>().Where(s => s.Id == acmeSchedule.ScheduleId).SingleOrDefaultAsync(ct);
        var globexAfter = await Db.From<ScheduleEntity>().Where(s => s.Id == globexSchedule.ScheduleId).SingleOrDefaultAsync(ct);
        var globexStateAfter = await Db.From<ScheduleStateEntity>().Where(s => s.Id == globexSchedule.ScheduleId).SingleOrDefaultAsync(ct);

        Assert.Equal(ScheduleStatusCode.Paused, acmeAfter!.Status);
        Assert.Null(acmeStateAfter!.NextEvaluationAtUtc);
        Assert.Equal(ScheduleStatusCode.Active, globexAfter!.Status);
        Assert.NotNull(globexStateAfter!.NextEvaluationAtUtc);

        var pausedEvents = await Db.From<EventEntity>()
            .Where(e => e.NamespaceId == ns && e.DefinitionId == acmeSchedule.DefinitionId && e.EventCode == EventCode.SchedulePaused)
            .ToListAsync(ct);
        var ev = Assert.Single(pausedEvents);
        Assert.Equal("acme-sched", EventDetail(ev, "schedule"));
        Assert.Equal("firing-failed", EventDetail(ev, "reason"));
        Assert.Equal(acmeId, ev.TenantId);
    }

    private async Task<(ScheduleEntity Config, ScheduleStateEntity State)> ScheduleAsync(string jobName, CancellationToken ct)
    {
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var definition = await Db.From<DefinitionEntity>()
            .Where(d => d.NamespaceId == ns && d.DefinitionName == jobName)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(definition);
        var config = await Db.From<ScheduleEntity>()
            .Where(s => s.DefinitionId == definition.Id && s.ScheduleName == FiringFailurePolicyManifest.ScheduleName)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(config);
        var state = await Db.From<ScheduleStateEntity>().Where(s => s.Id == config.Id).SingleOrDefaultAsync(ct);
        Assert.NotNull(state);
        return (config, state);
    }

    // The firing's only attempt is in flight on a lease that lapsed, and recovery finds it.
    private async Task LoseTheAttemptAsync(long slotId, int workerId, int ns, CancellationToken ct)
    {
        Assert.Equal(
            1,
            await Db.From<JobStateEntity>()
                .Where(r => r.Id == slotId)
                .UpdateOnlyAsync(
                    () =>
                        new JobStateEntity
                        {
                            Status = JobStatusCode.Executing,
                            LeasedByWorkerId = workerId,
                            LeaseExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5),
                        },
                    ct
                )
        );

        await ChaosSpecHelpers.ReclaimAsync(Services, ns, ct);
    }

    private async Task<DateTime> CursorAsync(long slotId, CancellationToken ct)
    {
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.NotNull(schedule.NextOccurrenceAtUtc);
        return schedule.NextOccurrenceAtUtc!.Value;
    }

    private async Task AdmitAtAsync(long slotId, DateTime nowUtc, CancellationToken ct)
    {
        Clock.AdvanceTo(nowUtc);
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
    }
}
