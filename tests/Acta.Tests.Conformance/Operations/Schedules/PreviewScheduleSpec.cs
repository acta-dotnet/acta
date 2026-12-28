using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>Conformance for a schedule preview that starts at an instant the caller gives in place of the clock.</summary>
[ConformanceSpec(
    "schedule.preview-from",
    "PreviewSchedule walks a schedule from an instant the caller gives",
    Area = "Scheduling",
    Contract = "A schedule preview with a start instant answers the occurrences strictly after it, on the schedule's own grid, and moves no cursor."
)]
[Deploys("recurring-ping")]
public sealed class PreviewScheduleSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<PreviewScheduleSpec>>
{
    [Fact(DisplayName = "A preview from an instant answers the occurrences strictly after it and moves no cursor")]
    public async Task A_preview_starts_after_the_given_instant()
    {
        var ct = TestContext.Current.CancellationToken;
        var nightly = await UpsertAsync("nightly", "0 2 * * *", ct);
        var before = await Jobs.Schedules.GetAsync(nightly, ct);

        // 03:00 at +01:00 is 02:00 UTC, an occurrence itself, so the first one answered is the day after.
        var from = new DateTimeOffset(2031, 1, 1, 3, 0, 0, TimeSpan.FromHours(1));
        var preview = await Jobs.Schedules.PreviewFromAsync(nightly, from, count: 3, ct: ct);

        Assert.NotNull(preview);
        var second = new DateTime(2031, 1, 2, 2, 0, 0, DateTimeKind.Utc);
        Assert.Equal([second, second.AddDays(1), second.AddDays(2)], preview.NextOccurrencesUtc);
        var after = await Jobs.Schedules.GetAsync(nightly, ct);
        Assert.Equal((before!.NextOccurrenceAtUtc, before.Version), (after!.NextOccurrenceAtUtc, after.Version));
    }

    [Fact(DisplayName = "An interval previewed from between two ticks stays on the schedule's own grid")]
    public async Task An_interval_keeps_its_grid()
    {
        var ct = TestContext.Current.CancellationToken;
        var hourly = await UpsertAsync("hourly", "1h", ct);
        var tick = (await Jobs.Schedules.GetAsync(hourly, ct))!.NextOccurrenceAtUtc!.Value;

        var preview = await Jobs.Schedules.PreviewFromAsync(hourly, new DateTimeOffset(tick).AddMinutes(10), count: 2, ct: ct);

        Assert.Equal([tick.AddHours(1), tick.AddHours(2)], preview!.NextOccurrencesUtc);
    }

    [Fact(DisplayName = "A schedule that does not exist previews as null from an instant too")]
    public async Task An_absent_schedule_is_null()
    {
        var ct = TestContext.Current.CancellationToken;
        var absent = new ScheduleLookup(TestNamespace, "recurring-ping", Unique("absent"));

        Assert.Null(await Jobs.Schedules.PreviewFromAsync(absent, DateTimeOffset.UtcNow, ct: ct));
    }

    private async Task<ScheduleLookup> UpsertAsync(string name, string expression, CancellationToken ct)
    {
        var schedule = new ScheduleLookup(TestNamespace, "recurring-ping", Unique(name));
        var created = await Jobs.Schedules.UpsertAsync(schedule, new UpsertScheduleRequest(Expression: expression), ct);
        Assert.Equal(ControlAction.Applied, created.Action);
        return schedule;
    }
}
