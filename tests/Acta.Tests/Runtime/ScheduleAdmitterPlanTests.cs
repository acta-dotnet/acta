using System.Text;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The plan one admission pass builds from the due schedules it read: a group's ordinal is its index and its rows carry
/// it, and the details each decision's event stores are written here in full.
/// </summary>
public sealed class ScheduleAdmitterPlanTests
{
    private static readonly DateTime Now = new(2026, 11, 7, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Each_group_takes_its_index_and_its_rows_carry_it()
    {
        var plan = Plan(Slot(jobId: 11, scheduleId: 1), Slot(jobId: 12, scheduleId: 2), ScheduleAdmitterLoopTests.Due());

        Assert.Equal([0, 1, 2], plan.Groups.Select(g => g.Ordinal));
        Assert.Equal([11, 12, null], plan.Groups.Select(g => g.JobId));
        Assert.Equal([(1, 0), (2, 1), (7, 2)], plan.Rows.Select(r => (r.ScheduleId, r.GroupOrdinal)));
    }

    [Fact]
    public void An_admitted_occurrence_records_its_schedule_its_instants_and_the_firing_it_became()
    {
        var plan = Plan(ScheduleAdmitterLoopTests.Due());

        var firing = FiringEnvelope.FromJson(Encoding.UTF8.GetBytes(Assert.Single(plan.Groups).Envelope!))!;
        Assert.Equal(
            $$"""{"schedule":"every-minute","occurrence":"2026-11-07T11:59:59.000Z","coveredThrough":"2026-11-07T11:59:59.000Z","firingId":"{{firing.FiringId:N}}"}""",
            Assert.Single(plan.Rows).AdmittedDetails
        );
        // A schedule that names no zone is resolved in UTC, and the handler is told so.
        Assert.Equal("UTC", Assert.Single(firing.Contributors).TimeZoneId);
    }

    [Fact]
    public void A_skipped_range_records_its_instants_and_why()
    {
        var due = ScheduleAdmitterLoopTests.Due();

        // At capacity under Skip, the occurrence a free schedule would have admitted.
        var full = Plan(due with { OutstandingCount = 1, FullBehavior = ScheduleFullBehaviorCode.Skip });
        Assert.False(Assert.Single(full.Groups).Admit);
        Assert.Null(Assert.Single(full.Rows).AdmittedDetails);
        Assert.Equal(
            """{"schedule":"every-minute","from":"2026-11-07T11:59:59.000Z","through":"2026-11-07T11:59:59.000Z","reason":"capacity"}""",
            Assert.Single(full.Rows).SkippedDetails
        );

        // After downtime under the Skip misfire policy, every missed occurrence but the latest; the policy alone decided it.
        var late = Plan(due with { MisfireStrategy = MisfireStrategyCode.Skip, NextOccurrenceAtUtc = Now.AddMinutes(-10) });
        Assert.Equal(
            """{"schedule":"every-minute","from":"2026-11-07T11:50:00.000Z","through":"2026-11-07T11:59:00.000Z"}""",
            Assert.Single(late.Rows).SkippedDetails
        );

        // A cursor before the schedule's start, which its source no longer produces.
        var moved = Plan(due with { StartAtUtc = Now.AddHours(1) });
        Assert.Equal(
            """{"schedule":"every-minute","from":"2026-11-07T11:59:59.000Z","through":"2026-11-07T11:59:59.000Z","reason":"source-changed"}""",
            Assert.Single(moved.Rows).SkippedDetails
        );
    }

    private static AdmitScheduleFiringsCommand Plan(params DueSchedule[] due) =>
        ScheduleAdmitter.Plan(namespaceId: 1, due, Now, static timing => new ScheduleSource(timing, null, null));

    // A due schedule on an Idle slot with no firing outstanding, which a pass admits.
    private static DueSchedule Slot(long jobId, int scheduleId) =>
        ScheduleAdmitterLoopTests.Due() with
        {
            ScheduleId = scheduleId,
            JobId = jobId,
            SlotStatus = JobStatusCode.Idle,
            SlotVersion = 1,
        };
}
