using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// End-to-end firing behavior of schedule pause/resume on a live recurring slot: a paused schedule admits nothing,
/// and a timed pause ends when the admitter reaches its expiry, flipping the schedule back to Active, clearing the
/// pause, and emitting the pause-expired event. The end follows the misfire policy as of that instant: an occurrence
/// at or after it is admitted, the ones inside the window fire once where the schedule names no strategy and are
/// skipped under Skip, and an end with nothing due admits nothing.
/// </summary>
[ConformanceSpec(
    "schedule.pause-firing",
    "A paused schedule admits nothing, and a timed pause ends by the misfire policy",
    Area = "Scheduling",
    Contract = "A paused schedule admits nothing, and a timed pause ends at its expiry by the misfire policy, admitting only an occurrence due by then."
)]
[Deploys("recurring-ping", "recurring-ping-skip")]
public sealed class SchedulePauseFiringSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<SchedulePauseFiringSpec>>
{
    // Live schedule cursors are this spec's subject; the harness default would park them.
    protected override bool ParkScheduleSlots => false;

    private const string JobName = "recurring-ping";

    // The same job with Skip stated; the facts on it run its slot alone, so the two never share a firing.
    private const string SkipJobName = "recurring-ping-skip";
    private const string ScheduleName = "every-5-minutes";

    private FakeClock Clock { get; set; } = null!;

    private ISchedules Schedules => Services.GetRequiredService<IJobs>().Schedules;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        Clock = FakeClock.AtRealMinute();
        services.AddSingleton<IActaClock>(Clock);
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(DisplayName = "An indefinitely paused schedule admits nothing at its occurrence")]
    public async Task Indefinitely_paused_schedule_admits_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct);
        var occurrence = await ScheduleCursorAsync(slotId, ct);

        var result = await Schedules.PauseAsync(Lookup(), ct: ct);
        Assert.Equal(ControlAction.Applied, result.Action);

        // The lone schedule is paused: the pass at its occurrence admits no firing, so a tick claims nothing.
        await AdmitAtAsync(occurrence, ct);
        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Equal(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Empty(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    [Fact(DisplayName = "A timed pause ends at its expiry, admits the occurrence due by then, returns to Active, and emits pause-expired")]
    public async Task Timed_pause_ends_and_admits_at_its_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct);

        var until = await ScheduleCursorAsync(slotId, ct);
        var paused = await Schedules.PauseAsync(Lookup(), untilUtc: until, ct: ct);
        Assert.Equal(ControlAction.Applied, paused.Action);

        // The admitter reaches the pause expiry: the pause ends, and the occurrence due at that instant is admitted.
        await AdmitAtAsync(until, ct);
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(slotId, ct)).Status);
        Assert.NotEqual(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));

        {
            var schedule = await ScheduleAsync(Db, slotId, ct);
            Assert.Equal(ScheduleStatus.Active, schedule.Status);
            Assert.Null(schedule.PausedUntilUtc);
        }

        var events = await GetEventsByJobId.Run(Services, slotId, ct);
        Assert.Contains(EventCode.SchedulePauseExpired, events.Select(e => e.EventCode));
    }

    [Fact(DisplayName = "A timed pause that ends on a slot recorded below Audit still writes pause-expired, and no admission event")]
    public async Task Pause_end_is_recorded_below_audit()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await SlotIdAsync(ct);
        await JobStateStaging.SetEventRecordingAsync(Db, slotId, EventRecording.Failures, ct);
        var until = await ScheduleCursorAsync(slotId, ct);
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(), untilUtc: until, ct: ct)).Action);

        await AdmitAtAsync(until, ct);

        // The schedule went back to Active, which is recorded at every level. The occurrence it admitted in the same
        // pass is a per-occurrence decision and stays at Audit.
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.SchedulePauseExpired, ct));
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.ScheduleAdmitted, ct));
    }

    [Fact(DisplayName = "A timed pause whose window holds no occurrence ends at its expiry without admitting anything")]
    public async Task Timed_pause_with_nothing_due_ends_without_a_firing()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct);

        var occurrence = await ScheduleCursorAsync(slotId, ct);
        // The occurrence is at least a minute ahead of the clock, so thirty seconds before it is still ahead.
        var until = occurrence.AddSeconds(-30);
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(), untilUtc: until, ct: ct)).Action);

        await AdmitAtAsync(until, ct);
        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Empty(RecurringPingHandler.TriggersFor(TestNamespace));
        var schedule = await ScheduleAsync(Db, slotId, ct);
        Assert.Equal(ScheduleStatus.Active, schedule.Status);
        Assert.Null(schedule.PausedUntilUtc);
        Assert.Equal(occurrence, schedule.NextOccurrenceAtUtc);
        Assert.Equal(occurrence, schedule.NextEvaluationAtUtc);

        // The occurrence the pause never covered fires on time, once.
        await AdmitAtAsync(occurrence, ct);
        Assert.NotEqual(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    [Fact(DisplayName = "With no strategy named the occurrences inside a timed pause fire once at its expiry")]
    public async Task Timed_pause_catches_up_once_for_its_window_by_default()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct);

        // The pause covers two occurrences and ends ninety seconds after the second, past the grace of both.
        var first = await ScheduleCursorAsync(slotId, ct);
        var until = first.AddMinutes(5).AddSeconds(90);
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(), untilUtc: until, ct: ct)).Action);

        await AdmitAtAsync(until, ct);
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.ScheduleSkipped, ct));
        Assert.Equal(first.AddMinutes(10), (await ScheduleAsync(Db, slotId, ct)).NextOccurrenceAtUtc);

        // The one firing stands for both: its occurrence is the first, and it covers through the second.
        var firing = await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == slotId && c.Kind == CheckpointKind.Firing)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(firing);
        var covered = Assert.Single(FiringEnvelope.FromJson(firing.Value)!.Contributors);
        Assert.Equal(first, covered.OccurrenceAtUtc);
        Assert.Equal(first.AddMinutes(5), covered.CoveredThroughUtc);

        Assert.NotEqual(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    [Fact(DisplayName = "Under Skip an occurrence inside a timed pause is skipped at its expiry, not admitted late")]
    public async Task Timed_pause_skips_an_occurrence_inside_its_window()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct, SkipJobName);

        // The pause ends thirty seconds after the occurrence, inside the grace: only the pause can skip it.
        var missed = await ScheduleCursorAsync(slotId, ct);
        var until = missed.AddSeconds(30);
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(SkipJobName), untilUtc: until, ct: ct)).Action);

        await AdmitAtAsync(until, ct);
        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Empty(RecurringPingHandler.TriggersFor(TestNamespace));
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.ScheduleSkipped, ct));
        var next = missed.AddMinutes(5);
        Assert.Equal(next, (await ScheduleAsync(Db, slotId, ct)).NextOccurrenceAtUtc);

        await AdmitAtAsync(next, ct);
        Assert.NotEqual(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    [Fact(
        DisplayName = "Under Skip an occurrence inside a timed pause stays skipped when the pause ends on a busy job that frees inside the grace"
    )]
    public async Task Timed_pause_ending_on_a_busy_job_skips_its_window()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var slotId = await SlotIdAsync(ct, SkipJobName);

        // The first occurrence is admitted and left outstanding, so the job is busy when the pause ends.
        var first = await ScheduleCursorAsync(slotId, ct);
        await AdmitAtAsync(first, ct);
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(slotId, ct)).Status);
        var missed = first.AddMinutes(5);
        var until = missed.AddSeconds(30);
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(SkipJobName), untilUtc: until, ct: ct)).Action);

        await AdmitAtAsync(until, ct);
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.ScheduleSkipped, ct));
        Assert.Equal(missed.AddMinutes(5), (await ScheduleAsync(Db, slotId, ct)).NextOccurrenceAtUtc);

        // The outstanding firing runs and the job frees fifteen seconds on, with the skipped occurrence still in its grace.
        Assert.NotEqual(RunOnceStatus.NothingClaimed, await Runtime.RunOnceAsync(slotId, ct));
        await AdmitAtAsync(until.AddSeconds(15), ct);

        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
    }

    private ScheduleLookup Lookup(string jobName = JobName) => new(TestNamespace, jobName, ScheduleName);

    private Task<long> SlotIdAsync(CancellationToken ct, string jobName = JobName) =>
        ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);

    private async Task<DateTime> ScheduleCursorAsync(long slotId, CancellationToken ct)
    {
        var schedule = await ScheduleAsync(Db, slotId, ct);
        Assert.NotNull(schedule.NextOccurrenceAtUtc);
        return schedule.NextOccurrenceAtUtc!.Value;
    }

    private async Task AdmitAtAsync(DateTime nowUtc, CancellationToken ct)
    {
        Clock.AdvanceTo(nowUtc);
        await Runtime.AdmitOnceAsync(TestNamespace, ct);
    }

    private static async Task<ScheduleRow> ScheduleAsync(IDbSession session, long slotId, CancellationToken ct) =>
        Assert.Single(await ScheduleTestOps.ReadAsync(session, slotId, ct));
}
