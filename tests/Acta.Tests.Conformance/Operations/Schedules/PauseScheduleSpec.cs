using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>Conformance for operator schedule pause: the schedule leaves the admitter's seek with its cursor kept, a timed pause ends on its own, and the pause survives redeploy.</summary>
[ConformanceSpec(
    "schedule.pause",
    "Operator pause takes a schedule out of admission and survives redeploy",
    Area = "Scheduling",
    Contract = "Pausing a schedule keeps its cursor, leaves its slot alone, is re-evaluated at a timed expiry and not before, and survives catalog re-sync."
)]
public sealed class PauseScheduleSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const string Cron5 = "*/5 * * * *";

    private ISchedules Schedules => Services.GetRequiredService<IJobs>().Schedules;

    private (IDbSession Db, ISqlDialect Dialect) Store() => (Db, Services.GetRequiredService<ISqlDialect>());

    // Floor to whole seconds so synthetic cursors round-trip exactly through every provider's catalog
    // cursor storage (SQL Server binds catalog cursors at DATETIME2(3) while its clock is DATETIME2(7)).
    private static DateTime FloorSeconds(DateTime t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Kind);

    private async Task<DateTime> NowAsync(CancellationToken ct) => await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);

    private ScheduleLookup Lookup(string jobName, string scheduleName) => new(TestNamespace, jobName, scheduleName);

    private static SlotSchedule Slot(
        string name,
        DateTime? cursor,
        MisfireStrategy misfire = MisfireStrategy.Skip,
        string? description = null
    ) => new(name, Cron5, null, misfire, ScheduleExpressionKind.Cron, description, cursor);

    private async Task<int> CreateDefinitionAsync(
        IDbSession db,
        ISqlDialect dialect,
        string jobName,
        CancellationToken ct,
        EventRecording recording = EventRecording.Audit
    )
    {
        var map = await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [Def(jobName) with { EventRecording = recording }], ct);
        return map[jobName];
    }

    private async Task RegisterAsync(
        IDbSession db,
        ISqlDialect dialect,
        int defId,
        string jobName,
        IReadOnlyList<SlotSchedule> schedules,
        CancellationToken ct
    )
    {
        var definition = new DefinitionSchedules(
            NamespaceId: TestNamespaceId,
            DefinitionId: defId,
            InputFormatId: 0,
            Input: ReadOnlyMemory<byte>.Empty,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Schedules: schedules
        );
        await ScheduleTestOps.RegisterAsync(Services, [definition], ct);
    }

    private async Task ReReconcileAsync(
        IDbSession db,
        ISqlDialect dialect,
        int defId,
        string jobName,
        DateTime now,
        CancellationToken ct,
        string? description = null
    )
    {
        var stored = (
            await Services.GetRequiredService<ListScheduleStatesHandler>().HandleAsync(new ListScheduleStatesQuery(TestNamespaceId), ct)
        ).States;
        var storedForDef = stored.Where(s => s.DefinitionId == defId).ToDictionary(s => s.ScheduleName, s => s, StringComparer.Ordinal);
        var declared = new[]
        {
            new ScheduleDescriptor(jobName, "only", Cron5, null, MisfireStrategy.Skip, ScheduleExpressionKind.Cron, description, []),
        };
        await RegisterAsync(
            db,
            dialect,
            defId,
            jobName,
            ScheduleRegistrationPlan.Plan(declared, storedForDef, now, t => new ScheduleSource(t, null, null)),
            ct
        );
    }

    private Task<long> SlotIdAsync(string jobName, CancellationToken ct) => ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);

    private IJobs Jobs() => Services.GetRequiredService<IJobs>();

    private async Task<ScheduleRow> ScheduleAsync(IDbSession session, string jobName, string scheduleName, CancellationToken ct)
    {
        var slotId = await SlotIdAsync(jobName, ct);
        return Assert.Single(await ScheduleTestOps.ReadAsync(session, slotId, ct), s => s.ScheduleName == scheduleName);
    }

    private async Task<TestJobRow> SlotAsync(string jobName, CancellationToken ct)
    {
        var slotId = await SlotIdAsync(jobName, ct);
        return await ReadJobAsync(slotId, ct);
    }

    private static JobDescriptor Def(string name) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriority.Bulk,
            MaxAttempts: 1,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );

    [Fact(
        DisplayName = "Pause keeps the schedule's cursor, takes it out of the admitter's seek, and leaves its sibling and the slot alone"
    )]
    public async Task Pausing_one_of_several_schedules_keeps_its_cursor_and_leaves_the_rest_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("min");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);

        var soon = now.AddMinutes(10);
        var late = now.AddMinutes(20);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("soon", soon), Slot("late", late)], ct);

        var result = await Schedules.PauseAsync(Lookup(jobName, "late"), untilUtc: null, reasonMessage: "drain", ct: ct);
        Assert.Equal(ControlAction.Applied, result.Action);
        Assert.Equal(ScheduleStatus.Paused, result.Status);

        var paused = await ScheduleAsync(Db, jobName, "late", ct);
        Assert.Equal(ScheduleStatus.Paused, paused.Status);
        Assert.Null(paused.PausedUntilUtc);
        Assert.Equal(late, paused.NextOccurrenceAtUtc); // a pause never moves the schedule's own cursor
        Assert.Null(paused.NextEvaluationAtUtc); // nothing timed ends an indefinite pause

        var sibling = await ScheduleAsync(Db, jobName, "soon", ct);
        Assert.Equal(soon, sibling.NextEvaluationAtUtc);
        var slot = await SlotAsync(jobName, ct);
        Assert.Equal(JobStatus.Idle, slot.Status);
        Assert.Null(slot.NextRunAtUtc);
    }

    [Fact(DisplayName = "Pausing the only schedule leaves the slot Idle, and a resume returns the schedule to the admitter at once")]
    public async Task Pausing_the_only_schedule_leaves_the_slot_idle_and_resume_returns_it_to_the_admitter()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("solo");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(5))], ct);

        var paused = await Schedules.PauseAsync(Lookup(jobName, "only"), ct: ct);
        Assert.Equal(ControlAction.Applied, paused.Action);

        {
            var slot = await SlotAsync(jobName, ct);
            Assert.Equal(JobStatus.Idle, slot.Status);
            Assert.Null(slot.NextRunAtUtc);
        }

        var resumed = await Schedules.ResumeAsync(Lookup(jobName, "only"), ct: ct);
        Assert.Equal(ControlAction.Applied, resumed.Action);
        Assert.Equal(ScheduleStatus.Active, resumed.Status);

        {
            var schedule = await ScheduleAsync(Db, jobName, "only", ct);
            Assert.Equal(ScheduleStatus.Active, schedule.Status);
            Assert.Null(schedule.PausedUntilUtc);
            Assert.Equal(ScheduleEvaluationStatus.Resumed, schedule.EvaluationStatus);
            Assert.InRange(schedule.NextEvaluationAtUtc!.Value, now, now.AddMinutes(1));

            var slot = await SlotAsync(jobName, ct);
            Assert.Equal(JobStatus.Idle, slot.Status);
            Assert.Null(slot.NextRunAtUtc);
        }
    }

    [Fact(DisplayName = "A timed pause sets the schedule's next evaluation to the pause expiry")]
    public async Task Timed_pause_sets_the_next_evaluation_to_the_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("timed");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(30))], ct);

        var until = now.AddMinutes(10);
        var result = await Schedules.PauseAsync(Lookup(jobName, "only"), untilUtc: until, ct: ct);
        Assert.Equal(ControlAction.Applied, result.Action);
        Assert.Equal(until, result.PausedUntilUtc);

        var schedule = await ScheduleAsync(Db, jobName, "only", ct);
        Assert.Equal(ScheduleStatus.Paused, schedule.Status);
        Assert.Equal(until, schedule.PausedUntilUtc);
        Assert.Equal(until, schedule.NextEvaluationAtUtc); // the admitter ends the pause at its expiry

        var slot = await SlotAsync(jobName, ct);
        Assert.Equal(JobStatus.Idle, slot.Status);
        Assert.Null(slot.NextRunAtUtc);
    }

    [Fact(DisplayName = "A timed pause with an expiry in the past is rejected")]
    public async Task A_timed_pause_in_the_past_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("past");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(5))], ct);

        var result = await Schedules.PauseAsync(Lookup(jobName, "only"), untilUtc: now.AddMinutes(-1), ct: ct);
        Assert.Equal(ControlAction.Rejected, result.Action);
    }

    [Fact(DisplayName = "An orphaned schedule cannot be paused or resumed")]
    public async Task An_orphaned_schedule_cannot_be_paused_or_resumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("orphan");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("gone", now.AddMinutes(5))], ct);

        // Re-register with no declared schedules: the orphan sweep orphans "gone".
        await RegisterAsync(db, dialect, defId, jobName, [], ct);

        Assert.Equal(ControlAction.NotFound, (await Schedules.PauseAsync(Lookup(jobName, "gone"), ct: ct)).Action);
        Assert.Equal(ControlAction.NotFound, (await Schedules.ResumeAsync(Lookup(jobName, "gone"), ct: ct)).Action);
    }

    [Fact(DisplayName = "Catalog re-registration preserves operator pause state")]
    public async Task Catalog_re_registration_does_not_wipe_operator_pause_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("redeploy");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(30))], ct);

        var until = now.AddMinutes(45);
        await Schedules.PauseAsync(Lookup(jobName, "only"), untilUtc: until, ct: ct);

        // Re-run a deploy's catalog reconcile for the same definition (ListScheduleStates -> ScheduleRegistrationPlan ->
        // RegisterSchedules), exactly as CatalogRegistrar.ReconcileSchedulesAsync does.
        await ReReconcileAsync(db, dialect, defId, jobName, now, ct);

        var schedule = await ScheduleAsync(Db, jobName, "only", ct);
        Assert.Equal(ScheduleStatus.Paused, schedule.Status);
        Assert.Equal(until, schedule.PausedUntilUtc);
        Assert.Equal(until, schedule.NextEvaluationAtUtc);
    }

    [Fact(DisplayName = "Orphaning a timed-paused schedule clears the pause deadline along with the status")]
    public async Task Orphaning_a_paused_schedule_clears_its_pause_deadline()
    {
        // ck_schedules_paused_pair only allows a pause deadline while the row is Paused, so the
        // reconcile that orphans a declaration must clear it in the same write. An orphaned schedule
        // cannot fire, which makes a pending expiry meaningless anyway.
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("orphan-paused");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(30))], ct);

        await Schedules.PauseAsync(Lookup(jobName, "only"), untilUtc: now.AddMinutes(45), ct: ct);

        // Re-register with the declaration gone: reconciliation orphans the surviving row.
        await RegisterAsync(db, dialect, defId, jobName, [], ct);

        var schedule = await ScheduleAsync(Db, jobName, "only", ct);
        Assert.Equal(ScheduleStatus.Orphaned, schedule.Status);
        Assert.Null(schedule.PausedUntilUtc);
        Assert.Null(schedule.NextOccurrenceAtUtc);
        Assert.Null(schedule.NextEvaluationAtUtc);
    }

    // An operator's pause changes what runs, so it leaves its event whatever the definition records.
    [Fact(DisplayName = "A pause or a resume that changes nothing answers AlreadyInState and records no event")]
    public async Task A_pause_or_a_resume_that_changes_nothing_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("repeat");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(30))], ct);
        var lookup = Lookup(jobName, "only");
        var until = now.AddMinutes(10);

        var paused = await Schedules.PauseAsync(lookup, untilUtc: until, ct: ct);
        var again = await Schedules.PauseAsync(lookup, untilUtc: until, ct: ct);
        Assert.Equal(ControlAction.Applied, paused.Action);
        Assert.Equal(ControlAction.AlreadyInState, again.Action);
        Assert.Equal((ScheduleStatus.Paused, until, paused.Version), (again.Status, again.PausedUntilUtc, again.Version));

        // Another end is a change: the pause moves and is recorded.
        var moved = await Schedules.PauseAsync(lookup, untilUtc: until.AddMinutes(5), ct: ct);
        Assert.Equal(ControlAction.Applied, moved.Action);

        var resumed = await Schedules.ResumeAsync(lookup, ct: ct);
        var resumedAgain = await Schedules.ResumeAsync(lookup, ct: ct);
        Assert.Equal(ControlAction.Applied, resumed.Action);
        Assert.Equal(ControlAction.AlreadyInState, resumedAgain.Action);
        Assert.Equal((ScheduleStatus.Active, resumed.Version), (resumedAgain.Status, resumedAgain.Version));

        var events = await GetEventsByJobId.Run(Services, await SlotIdAsync(jobName, ct), ct);
        Assert.Equal(2, events.Count(e => e.EventCode == EventCode.SchedulePaused));
        Assert.Single(events, e => e.EventCode == EventCode.ScheduleResumed);
    }

    [Fact(DisplayName = "A pause end between two milliseconds is stored at the earlier one, and its repeat changes nothing")]
    public async Task A_pause_end_is_cut_to_the_millisecond()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("fine");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(30))], ct);
        var lookup = Lookup(jobName, "only");
        var whole = now.AddMinutes(10).AddMilliseconds(7);
        var between = whole.AddTicks(1234);

        var paused = await Schedules.PauseAsync(lookup, untilUtc: between, ct: ct);
        var again = await Schedules.PauseAsync(lookup, untilUtc: between, ct: ct);

        Assert.Equal((ControlAction.Applied, whole), (paused.Action, paused.PausedUntilUtc));
        Assert.Equal((ControlAction.AlreadyInState, whole, paused.Version), (again.Action, again.PausedUntilUtc, again.Version));
    }

    [Theory(DisplayName = "Pause and resume are recorded against the slot job at every recording level")]
    [InlineData(EventRecording.Audit)]
    [InlineData(EventRecording.Failures)]
    public async Task Pause_and_resume_are_recorded_against_the_slot_job_at_every_recording_level(EventRecording recording)
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect) = Store();
        var now = FloorSeconds(await NowAsync(ct));
        var jobName = Unique("recorded");
        var defId = await CreateDefinitionAsync(db, dialect, jobName, ct, recording);
        await RegisterAsync(db, dialect, defId, jobName, [Slot("only", now.AddMinutes(5))], ct);

        await Schedules.PauseAsync(Lookup(jobName, "only"), reasonMessage: "maintenance", ct: ct);
        await Schedules.ResumeAsync(Lookup(jobName, "only"), ct: ct);

        var slotId = await SlotIdAsync(jobName, ct);
        var events = await GetEventsByJobId.Run(Services, slotId, ct);
        var paused = events.SingleOrDefault(e => e.EventCode == EventCode.SchedulePaused);
        var resumed = events.SingleOrDefault(e => e.EventCode == EventCode.ScheduleResumed);
        Assert.NotNull(paused);
        Assert.NotNull(resumed);
        // The schedule name rides the details; the operator's text is the message.
        Assert.Equal("only", paused!.Schedule);
        Assert.Equal("maintenance", paused.Message);
        Assert.Equal("only", resumed!.Schedule);
        Assert.Null(resumed.Message);
    }
}
