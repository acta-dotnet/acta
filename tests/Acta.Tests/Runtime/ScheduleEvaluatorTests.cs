using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// <see cref="ScheduleEvaluator"/> against each shape of cursor: not due, due on time, due late under each misfire
/// policy, parked on a busy or unavailable slot, every pause shape, an anchored interval, an exhausted or broken
/// source. The decision is the whole of what the admitter writes, so each fact asserts the fields that move.
/// </summary>
public class ScheduleEvaluatorTests
{
    private static DateTime Utc(int hour, int minute, int second = 0) => new(2024, 1, 2, hour, minute, second, DateTimeKind.Utc);

    private static readonly ScheduleTiming EveryMinute = new("* * * * *", ScheduleExpressionKindCode.Cron, "UTC", null);

    private static readonly ScheduleTiming Daily = new("0 9 * * *", ScheduleExpressionKindCode.Cron, "UTC", null);

    private static ScheduleCursor Active(DateTime? next) => new(next, ScheduleStatusCode.Active, null);

    private static ScheduleEvaluation Evaluate(
        ScheduleTiming timing,
        ScheduleCursor cursor,
        DateTime now,
        MisfireStrategyCode misfire = MisfireStrategyCode.Skip,
        AdmissionCapacity capacity = AdmissionCapacity.Available,
        TimeSpan? expireAfter = null,
        ScheduleExpireActionCode expireAction = ScheduleExpireActionCode.Unspecified,
        IActaCalendar? calendar = null
    ) =>
        ScheduleEvaluator.Evaluate(
            new ScheduleSource(timing, calendar, null),
            new SchedulePolicy(misfire, expireAfter, expireAction),
            cursor,
            capacity,
            now
        );

    [Fact]
    public void An_occurrence_ahead_is_the_next_evaluation_and_moves_nothing()
    {
        var cursor = Active(Utc(10, 5));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 4, 30));

        Assert.Null(d.Admit);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
        Assert.Equal(Utc(10, 5), d.NextEvaluationAtUtc);
        Assert.False(d.Changes(cursor, Utc(10, 5)));
    }

    [Fact]
    public void A_due_occurrence_within_the_grace_is_admitted_and_the_cursor_moves_past_it()
    {
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 5, 20));

        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 5)), d.Admit);
        Assert.Null(d.SkippedFromUtc);
        Assert.Equal(Utc(10, 6), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(10, 6), d.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
    }

    [Fact]
    public void Skip_admits_the_latest_due_occurrence_and_audits_the_earlier_ones_as_skipped()
    {
        // 10:05, 10:06, and 10:07 are due; only 10:07 is within the grace of 10:07:30.
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 7, 30));

        Assert.Equal(new AdmittedOccurrence(Utc(10, 7), Utc(10, 7)), d.Admit);
        Assert.Equal(Utc(10, 5), d.SkippedFromUtc);
        Assert.Equal(Utc(10, 6), d.SkippedThroughUtc);
        Assert.Equal(Utc(10, 8), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void Skip_passes_over_an_occurrence_missed_beyond_the_grace_and_waits_for_the_next()
    {
        var d = Evaluate(Daily, Active(Utc(9, 0)), Utc(11, 0));

        Assert.Null(d.Admit);
        Assert.Equal(Utc(9, 0), d.SkippedFromUtc);
        Assert.Equal(Utc(9, 0), d.SkippedThroughUtc);
        Assert.Equal(Utc(9, 0).AddDays(1), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(9, 0).AddDays(1), d.NextEvaluationAtUtc);
    }

    [Fact]
    public void CatchUpOnce_admits_the_earliest_due_occurrence_covering_through_the_latest()
    {
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 9, 30), MisfireStrategyCode.CatchUpOnce);

        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 9)), d.Admit);
        Assert.Null(d.SkippedFromUtc);
        Assert.Equal(Utc(10, 10), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void A_busy_slot_parks_the_schedule_until_settlement_wakes_it()
    {
        var cursor = Active(Utc(10, 5));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 7), capacity: AdmissionCapacity.Full);

        Assert.Null(d.Admit);
        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, d.Status);
        Assert.Null(d.NextEvaluationAtUtc);
        Assert.Equal(cursor.NextOccurrenceAtUtc, d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void An_unavailable_slot_parks_the_schedule_until_the_job_is_resumed()
    {
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 7), capacity: AdmissionCapacity.Unavailable);

        Assert.Null(d.Admit);
        Assert.Equal(ScheduleEvaluationStatusCode.JobUnavailable, d.Status);
        Assert.Null(d.NextEvaluationAtUtc);
    }

    [Fact]
    public void An_indefinite_pause_has_no_next_evaluation_and_keeps_its_cursor()
    {
        var cursor = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, null);

        var d = Evaluate(EveryMinute, cursor, Utc(10, 30));

        Assert.Null(d.Admit);
        Assert.False(d.PauseEnded);
        Assert.Null(d.NextEvaluationAtUtc);
        Assert.Equal(Utc(10, 5), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void A_timed_pause_ahead_wakes_at_its_end()
    {
        var cursor = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 20));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 7));

        Assert.False(d.PauseEnded);
        Assert.Equal(Utc(10, 20), d.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
    }

    [Fact]
    public void An_elapsed_timed_pause_skips_the_occurrences_inside_its_window_under_Skip()
    {
        // Paused at 10:05 until 10:20:30; now is 10:20:40, so 10:05 through 10:20 fell inside the window.
        var cursor = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 20, 30));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 20, 40));

        Assert.True(d.PauseEnded);
        Assert.Null(d.Admit);
        Assert.Equal(Utc(10, 5), d.SkippedFromUtc);
        Assert.Equal(Utc(10, 20), d.SkippedThroughUtc);
        Assert.Equal(Utc(10, 21), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(10, 21), d.NextEvaluationAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Under_Skip_a_timed_pause_ending_on_a_slot_that_takes_nothing_skips_its_window_at_that_pass(bool jobUnavailable)
    {
        // Paused at 10:05 until 10:05:30. The pass at 10:05:40 ends the pause on a slot that takes nothing, and the slot
        // frees at 10:05:50, with 10:05 still inside its grace.
        var paused = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 5, 30));

        var capacity = jobUnavailable ? AdmissionCapacity.Unavailable : AdmissionCapacity.Full;
        var ended = Evaluate(EveryMinute, paused, Utc(10, 5, 40), capacity: capacity);
        var freed = Evaluate(EveryMinute, Active(ended.NextOccurrenceAtUtc), Utc(10, 5, 50));

        Assert.True(ended.PauseEnded);
        Assert.Null(ended.Admit);
        Assert.Equal((Utc(10, 5), Utc(10, 5)), (ended.SkippedFromUtc, ended.SkippedThroughUtc));
        Assert.Equal(Utc(10, 6), ended.NextOccurrenceAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, ended.Status);
        Assert.Null(freed.Admit);
        Assert.Equal(Utc(10, 6), freed.NextOccurrenceAtUtc);
    }

    [Fact]
    public void Under_Skip_a_pause_ending_on_a_busy_slot_with_an_occurrence_since_due_fires_that_one_alone()
    {
        // Paused at 10:05 until 10:05:30. The pass at 10:06:00 ends the pause with 10:06 due as well, skips 10:05 and
        // parks on 10:06; the slot frees at that instant.
        var paused = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 5, 30));

        var ended = Evaluate(EveryMinute, paused, Utc(10, 6), capacity: AdmissionCapacity.Full);
        var freed = Evaluate(EveryMinute, Active(ended.NextOccurrenceAtUtc), Utc(10, 6));

        Assert.True(ended.PauseEnded);
        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, ended.Status);
        Assert.Equal((Utc(10, 5), Utc(10, 5)), (ended.SkippedFromUtc, ended.SkippedThroughUtc));
        Assert.Equal(Utc(10, 6), ended.NextOccurrenceAtUtc);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 6), Utc(10, 6)), freed.Admit);
        Assert.Null(freed.SkippedFromUtc);
    }

    [Fact]
    public void Under_Skip_a_pause_ending_on_a_busy_slot_leaves_no_occurrence_of_its_window_for_a_pausing_expiry()
    {
        // Paused at 10:05 until 10:05:30 under a two-minute expiry that pauses. The pass at 10:06:00 ends the pause on a
        // busy slot with 10:06 due as well; the slot is still busy at 10:07, when 10:05 would be two minutes old.
        var paused = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 5, 30));
        var expiry = TimeSpan.FromMinutes(2);

        var ended = Evaluate(
            EveryMinute,
            paused,
            Utc(10, 6),
            capacity: AdmissionCapacity.Full,
            expireAfter: expiry,
            expireAction: ScheduleExpireActionCode.Pause
        );
        var parked = new ScheduleCursor(ended.NextOccurrenceAtUtc, ScheduleStatusCode.Active, null, ended.Status);
        var busy = Evaluate(
            EveryMinute,
            parked,
            Utc(10, 7),
            capacity: AdmissionCapacity.Full,
            expireAfter: expiry,
            expireAction: ScheduleExpireActionCode.Pause
        );

        Assert.False(busy.PausedByExpiry);
        Assert.Null(busy.ExpiredFromUtc);
        Assert.Equal((Utc(10, 5), Utc(10, 5)), (ended.SkippedFromUtc, ended.SkippedThroughUtc));
        // The occurrence it waits on is 10:06, so the expiry wakes it when 10:06 ages past the expiry.
        Assert.Equal(Utc(10, 8), ended.NextEvaluationAtUtc);
    }

    [Fact]
    public void Under_Skip_a_pause_ending_expires_the_stale_part_of_its_window_and_skips_the_rest()
    {
        // Paused at 10:01 until 10:05:30 with a two-minute expiry. At 10:05:40, 10:01 through 10:03 are expired and
        // 10:04 and 10:05, inside the window, are skipped.
        var paused = new ScheduleCursor(Utc(10, 1), ScheduleStatusCode.Paused, Utc(10, 5, 30));

        var d = Evaluate(
            EveryMinute,
            paused,
            Utc(10, 5, 40),
            capacity: AdmissionCapacity.Full,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Continue
        );

        Assert.Null(d.Admit);
        Assert.Equal((Utc(10, 1), Utc(10, 3)), (d.ExpiredFromUtc, d.ExpiredThroughUtc));
        Assert.Equal((Utc(10, 4), Utc(10, 5)), (d.SkippedFromUtc, d.SkippedThroughUtc));
        Assert.Equal(Utc(10, 6), d.NextOccurrenceAtUtc);
        Assert.True(d.PauseEnded);
    }

    [Fact]
    public void A_cursor_the_source_moves_into_a_pause_window_keeps_the_pause_for_the_pass_that_decides_it()
    {
        // The cursor names 10:05, which the calendar no longer produces, and the pause runs until 10:10:30. The pass at
        // 10:10:31 moves the cursor to 10:10, inside the window, so the pause stays for the next pass to skip it by.
        var tenMinutes = new ScheduleTiming("ten-minutes", ScheduleExpressionKindCode.Calendar, "UTC", null);
        var paused = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 10, 30));

        var moved = Evaluate(tenMinutes, paused, Utc(10, 10, 31), calendar: new EveryTenMinutes());
        var atMoved = paused with { NextOccurrenceAtUtc = moved.NextOccurrenceAtUtc };
        var decided = Evaluate(tenMinutes, atMoved, Utc(10, 10, 32), calendar: new EveryTenMinutes());

        Assert.True(moved.SourceChanged);
        Assert.False(moved.PauseEnded);
        Assert.Equal(Utc(10, 10), moved.NextOccurrenceAtUtc);
        Assert.True(decided.PauseEnded);
        Assert.Null(decided.Admit);
        Assert.Equal((Utc(10, 10), Utc(10, 10)), (decided.SkippedFromUtc, decided.SkippedThroughUtc));
        Assert.Equal(Utc(10, 20), decided.NextOccurrenceAtUtc);
    }

    [Fact]
    public void A_cursor_moved_into_a_pause_window_expires_at_the_pause_end_without_pausing_again()
    {
        // The pass at 10:20:31 moved the cursor to 10:10, inside the pause that ran until 10:20:30. The next pass ends the
        // pause, so 10:10, past the two-minute expiry, expires as any stale backlog does at a pause's end.
        var tenMinutes = new ScheduleTiming("ten-minutes", ScheduleExpressionKindCode.Calendar, "UTC", null);
        var paused = new ScheduleCursor(Utc(10, 10), ScheduleStatusCode.Paused, Utc(10, 20, 30));

        var d = Evaluate(
            tenMinutes,
            paused,
            Utc(10, 20, 32),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Pause,
            calendar: new EveryTenMinutes()
        );

        Assert.True(d.PauseEnded);
        Assert.False(d.PausedByExpiry);
        Assert.Equal((Utc(10, 10), Utc(10, 10)), (d.ExpiredFromUtc, d.ExpiredThroughUtc));
        Assert.Equal(new AdmittedOccurrence(Utc(10, 20), Utc(10, 20)), d.Admit);
    }

    [Fact]
    public void An_elapsed_timed_pause_catches_up_once_on_the_occurrences_inside_its_window()
    {
        var cursor = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 20, 30));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 20, 40), MisfireStrategyCode.CatchUpOnce);

        Assert.True(d.PauseEnded);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 20)), d.Admit);
        Assert.Equal(Utc(10, 21), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void A_pause_ending_on_an_occurrence_admits_it()
    {
        var cursor = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 5));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 5, 10));

        Assert.True(d.PauseEnded);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 5)), d.Admit);
        Assert.Null(d.SkippedFromUtc);
    }

    [Fact]
    public void An_elapsed_timed_pause_with_nothing_due_resumes_without_admitting()
    {
        var cursor = new ScheduleCursor(Utc(10, 30), ScheduleStatusCode.Paused, Utc(10, 20));

        var d = Evaluate(EveryMinute, cursor, Utc(10, 21));

        Assert.True(d.PauseEnded);
        Assert.Null(d.Admit);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
        Assert.Equal(Utc(10, 30), d.NextEvaluationAtUtc);
        Assert.True(d.Changes(cursor, Utc(10, 30)));
    }

    [Fact]
    public void An_anchored_interval_steps_from_its_anchor_however_late_the_evaluation_is()
    {
        var timing = new ScheduleTiming("PT10M", ScheduleExpressionKindCode.Interval, null, Utc(9, 0));

        // Due at 9:10; evaluated at 9:33:30 the latest tick is 9:30 and the next is 9:40, not 9:43:30.
        var d = Evaluate(timing, Active(Utc(9, 10)), Utc(9, 33, 30), MisfireStrategyCode.CatchUpOnce);

        Assert.Equal(new AdmittedOccurrence(Utc(9, 10), Utc(9, 30)), d.Admit);
        Assert.Equal(Utc(9, 40), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void An_exhausted_source_has_no_next_evaluation()
    {
        var never = new ScheduleTiming("0 0 30 2 *", ScheduleExpressionKindCode.Cron, "UTC", null);

        var d = Evaluate(never, Active(null), Utc(10, 0));

        Assert.Equal(ScheduleEvaluationStatusCode.Exhausted, d.Status);
        Assert.Null(d.NextEvaluationAtUtc);
        Assert.Null(d.Admit);
    }

    [Fact]
    public void A_source_that_cannot_be_evaluated_keeps_its_cursor_and_retries_after_the_delay()
    {
        var broken = new ScheduleTiming("not a cron", ScheduleExpressionKindCode.Cron, "UTC", null);
        var cursor = Active(Utc(10, 5));

        var d = Evaluate(broken, cursor, Utc(10, 6));

        Assert.Equal(ScheduleEvaluationStatusCode.Failing, d.Status);
        Assert.Equal(Utc(10, 6) + ScheduleEvaluator.ErrorRetryDelay, d.NextEvaluationAtUtc);
        Assert.Equal(cursor.NextOccurrenceAtUtc, d.NextOccurrenceAtUtc);
        Assert.Null(d.Admit);
    }

    // A schedule stores its fingerprint, and a build that computes another for an unchanged declaration retimes the
    // schedule at its next deploy, so each value is pinned against a hash of the declaration's text computed outside the code.
    [Fact]
    public void A_fingerprint_is_the_hash_of_the_declaration_with_each_set_bound_marked()
    {
        var cron = new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null);
        var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal("c3555e02c9858fc7a8af1ff3e1a18bb4be9ca7a6b0269299219e7e70bd3167cc", TimingFingerprint.Compute(cron));
        Assert.Equal(
            "8b60d158eeda43b8c2c8dbf186d761abdb8e46da0fdced6cd84b96c9e7fb80ed",
            TimingFingerprint.Compute(cron with { StartAtUtc = start })
        );
        Assert.Equal(
            "4133273d7cb21c85b99d4297b18b1267f3f469fc93728020f167819855cac1b4",
            TimingFingerprint.Compute(cron with { EndBeforeUtc = end })
        );
        Assert.Equal(
            "3db2a93cc847e10a0fa07c64b000145d667f37cbf48dab41929d6ea5f9dda60c",
            TimingFingerprint.Compute(cron with { StartAtUtc = start, EndBeforeUtc = end })
        );
        Assert.Equal(
            "f3cb59fb80a761eb5b80ad894b13c77416ba0154e5c8cbcdb15dd4e04a8a1779",
            TimingFingerprint.Compute(new ScheduleTiming("5m", ScheduleExpressionKindCode.Interval, null, start))
        );
        Assert.Equal(
            "073f4eb604513ff7565164dec01a666ade57e3c689d9e94312a0885060357192",
            TimingFingerprint.Compute(cron with { TimeZoneId = " ", AvailabilityCalendarName = "office" })
        );
    }

    [Fact]
    public void The_fingerprint_follows_the_expression_the_zone_the_anchor_and_the_bounds_and_nothing_else()
    {
        var a = TimingFingerprint.Compute(new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null));

        Assert.Equal(
            a,
            TimingFingerprint.Compute(new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null))
        );
        Assert.NotEqual(
            a,
            TimingFingerprint.Compute(new ScheduleTiming("0 8 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null))
        );
        Assert.NotEqual(a, TimingFingerprint.Compute(new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "UTC", null)));
        var anchored = TimingFingerprint.Compute(new ScheduleTiming("PT5M", ScheduleExpressionKindCode.Interval, null, Utc(9, 0)));
        Assert.NotEqual(
            anchored,
            TimingFingerprint.Compute(new ScheduleTiming("PT5M", ScheduleExpressionKindCode.Interval, null, Utc(9, 5)))
        );
        Assert.Equal(64, a.Length);

        var start = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var cron = new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null);
        Assert.NotEqual(a, TimingFingerprint.Compute(cron with { StartAtUtc = start }));
        Assert.NotEqual(a, TimingFingerprint.Compute(cron with { EndBeforeUtc = end }));
        Assert.NotEqual(
            TimingFingerprint.Compute(cron with { StartAtUtc = start }),
            TimingFingerprint.Compute(cron with { EndBeforeUtc = start })
        );
        // Pinned: a bound enters the text only when set, so an unbounded timing's fingerprint, and every stored one, holds.
        Assert.Equal(
            "c7f4a72b75d7f76c9fb9371607dd6346a5282f3d5aebb274fba11797e1b338bb",
            TimingFingerprint.Compute(new ScheduleTiming("PT5M", ScheduleExpressionKindCode.Interval, null, Utc(9, 0)))
        );
    }

    [Fact]
    public void The_fingerprint_names_the_declared_zone_and_reads_nothing_of_the_hosts_rules_for_it()
    {
        var cron = new ScheduleTiming("0 9 * * *", ScheduleExpressionKindCode.Cron, "Europe/Ljubljana", null);

        // Pinned: the zone enters as its declared id, so every host hashes the declaration alike, whatever time-zone
        // data it reads for that zone, and a tzdata update retimes nothing.
        Assert.Equal("c3555e02c9858fc7a8af1ff3e1a18bb4be9ca7a6b0269299219e7e70bd3167cc", TimingFingerprint.Compute(cron));

        // The host is never asked: a zone it does not know hashes like any other id.
        Assert.NotEqual(TimingFingerprint.Compute(cron), TimingFingerprint.Compute(cron with { TimeZoneId = "Mars/Olympus-Mons" }));

        // A blank zone is UTC, as registration stores it.
        var utc = TimingFingerprint.Compute(cron with { TimeZoneId = "UTC" });
        Assert.Equal(utc, TimingFingerprint.Compute(cron with { TimeZoneId = null }));
        Assert.Equal(utc, TimingFingerprint.Compute(cron with { TimeZoneId = " " }));
    }

    [Fact]
    public void CatchUpLatest_admits_the_latest_due_occurrence_however_late_and_coalesces_the_earlier_ones()
    {
        // 10:05 through 10:09 are due at 10:12:30, all past the grace; the latest fires and the rest are a skipped range.
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 12, 30), MisfireStrategyCode.CatchUpLatest);

        Assert.Equal(new AdmittedOccurrence(Utc(10, 12), Utc(10, 12)), d.Admit);
        Assert.Equal(Utc(10, 5), d.SkippedFromUtc);
        Assert.Equal(Utc(10, 11), d.SkippedThroughUtc);
        Assert.Equal(Utc(10, 13), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void CatchUpAll_admits_the_earliest_due_occurrence_alone_and_is_due_again_at_once()
    {
        var d = Evaluate(EveryMinute, Active(Utc(10, 5)), Utc(10, 9, 30), MisfireStrategyCode.CatchUpAll);

        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 5)), d.Admit);
        Assert.Null(d.SkippedFromUtc);
        Assert.Equal(Utc(10, 6), d.NextOccurrenceAtUtc);
        // As of this pass and not of 10:06: the due read pages oldest first, and the backlog takes its turn in it.
        Assert.Equal(Utc(10, 9, 30), d.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
    }

    [Fact]
    public void Expiration_skips_the_occurrences_older_than_the_age_and_admits_the_rest()
    {
        // At 10:10 with a two-minute expiry, 10:05 through 10:08 are expired and 10:09 and 10:10 are due.
        var d = Evaluate(
            EveryMinute,
            Active(Utc(10, 5)),
            Utc(10, 10),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Continue
        );

        Assert.Equal(Utc(10, 5), d.ExpiredFromUtc);
        Assert.Equal(Utc(10, 8), d.ExpiredThroughUtc);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 9), Utc(10, 9)), d.Admit);
        Assert.Equal(Utc(10, 10), d.NextOccurrenceAtUtc);
        Assert.False(d.PausedByExpiry);
        Assert.Equal(Utc(10, 10), d.NextEvaluationAtUtc);
    }

    [Fact]
    public void Expiration_under_Pause_decides_the_due_range_and_then_pauses_the_schedule()
    {
        var d = Evaluate(
            EveryMinute,
            Active(Utc(10, 5)),
            Utc(10, 10),
            MisfireStrategyCode.Skip,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Pause
        );

        Assert.Equal(Utc(10, 5), d.ExpiredFromUtc);
        Assert.Equal(Utc(10, 8), d.ExpiredThroughUtc);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 10), Utc(10, 10)), d.Admit);
        Assert.Equal(Utc(10, 9), d.SkippedFromUtc);
        Assert.True(d.PausedByExpiry);
        Assert.Null(d.NextEvaluationAtUtc);
        Assert.Equal(Utc(10, 11), d.NextOccurrenceAtUtc);
    }

    [Fact]
    public void Expiration_with_nothing_due_left_moves_the_cursor_without_admitting()
    {
        // The 9:00 occurrence is three hours old at noon under a two-hour age, so it expires and tomorrow's is next.
        var d = Evaluate(
            Daily,
            Active(Utc(9, 0)),
            Utc(12, 0),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromHours(2),
            expireAction: ScheduleExpireActionCode.Continue
        );

        Assert.Null(d.Admit);
        Assert.Equal(Utc(9, 0), d.ExpiredFromUtc);
        Assert.Equal(Utc(9, 0), d.ExpiredThroughUtc);
        Assert.Equal(Utc(9, 0).AddDays(1), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(9, 0).AddDays(1), d.NextEvaluationAtUtc);
        Assert.True(d.Changes(Active(Utc(9, 0)), Utc(9, 0)));
    }

    [Fact]
    public void A_resume_and_an_elapsed_timed_pause_expire_the_stale_backlog_without_pausing_again()
    {
        var resumed = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.Resumed);
        var afterResume = Evaluate(
            EveryMinute,
            resumed,
            Utc(10, 10),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Pause
        );
        Assert.Equal(Utc(10, 8), afterResume.ExpiredThroughUtc);
        Assert.False(afterResume.PausedByExpiry);
        Assert.Equal(new AdmittedOccurrence(Utc(10, 9), Utc(10, 9)), afterResume.Admit);

        var timed = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Paused, Utc(10, 9, 30));
        var afterPause = Evaluate(
            EveryMinute,
            timed,
            Utc(10, 10),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Pause
        );
        Assert.True(afterPause.PauseEnded);
        Assert.False(afterPause.PausedByExpiry);
        Assert.Equal(Utc(10, 8), afterPause.ExpiredThroughUtc);
    }

    [Fact]
    public void A_parked_schedule_expires_its_stale_backlog_at_once_and_a_resumed_one_is_not_paused_for_it()
    {
        // Resumed at 10:10 with the cursor still on 10:05 under a two-minute expiry, while the slot is busy: 10:05
        // through 10:08 expire now, the schedule parks on 10:09, and the resume keeps the Pause action from firing.
        var resumed = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.Resumed);
        var d = Evaluate(
            EveryMinute,
            resumed,
            Utc(10, 10),
            MisfireStrategyCode.CatchUpAll,
            AdmissionCapacity.Full,
            TimeSpan.FromMinutes(2),
            ScheduleExpireActionCode.Pause
        );

        Assert.Null(d.Admit);
        Assert.Equal(Utc(10, 5), d.ExpiredFromUtc);
        Assert.Equal(Utc(10, 8), d.ExpiredThroughUtc);
        Assert.False(d.PausedByExpiry);
        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, d.Status);
        Assert.Equal(Utc(10, 11), d.NextEvaluationAtUtc);
        Assert.Equal(Utc(10, 9), d.NextOccurrenceAtUtc);

        // Woken by a settlement half a minute later, nothing stale is left, so the backlog is admitted, not paused.
        var woken = new ScheduleCursor(Utc(10, 9), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.Scheduled);
        var after = Evaluate(
            EveryMinute,
            woken,
            Utc(10, 10, 30),
            MisfireStrategyCode.CatchUpAll,
            expireAfter: TimeSpan.FromMinutes(2),
            expireAction: ScheduleExpireActionCode.Pause
        );
        Assert.Equal(new AdmittedOccurrence(Utc(10, 9), Utc(10, 9)), after.Admit);
        Assert.False(after.PausedByExpiry);
    }

    [Fact]
    public void A_parked_schedule_wakes_when_its_waiting_occurrence_expires_whatever_the_slot_holds()
    {
        // Parked on a young 10:05 under a two-minute expiry, the schedule wakes at 10:07, when 10:05 expires, rather
        // than waiting for a settlement that may never come.
        var parked = Evaluate(
            EveryMinute,
            Active(Utc(10, 5)),
            Utc(10, 6),
            MisfireStrategyCode.Skip,
            AdmissionCapacity.Full,
            TimeSpan.FromMinutes(2),
            ScheduleExpireActionCode.Pause
        );
        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, parked.Status);
        Assert.Equal(Utc(10, 7), parked.NextEvaluationAtUtc);

        // That wake finds the slot still busy, expires 10:05, and pauses the schedule for an operator.
        var woken = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.WaitingForCapacity);
        var d = Evaluate(
            EveryMinute,
            woken,
            Utc(10, 7),
            MisfireStrategyCode.Skip,
            AdmissionCapacity.Full,
            TimeSpan.FromMinutes(2),
            ScheduleExpireActionCode.Pause
        );
        Assert.Equal(Utc(10, 5), d.ExpiredFromUtc);
        Assert.True(d.PausedByExpiry);
        Assert.Null(d.NextEvaluationAtUtc);
    }

    [Fact]
    public void A_parked_schedule_whose_expiry_continues_waits_for_the_slot()
    {
        // Waking for each occurrence would record one expiry per occurrence while the slot stays busy; the settlement
        // decides the aged ones as one range instead.
        var parked = Evaluate(
            EveryMinute,
            Active(Utc(10, 5)),
            Utc(10, 6),
            MisfireStrategyCode.Skip,
            AdmissionCapacity.Full,
            TimeSpan.FromMinutes(2),
            ScheduleExpireActionCode.Continue
        );

        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, parked.Status);
        Assert.Null(parked.NextEvaluationAtUtc);
    }

    [Fact]
    public void A_parked_schedule_whose_backlog_expired_under_Pause_pauses_without_waiting_for_the_slot()
    {
        var d = Evaluate(
            EveryMinute,
            Active(Utc(10, 5)),
            Utc(10, 10),
            MisfireStrategyCode.Skip,
            AdmissionCapacity.Full,
            TimeSpan.FromMinutes(2),
            ScheduleExpireActionCode.Pause
        );

        Assert.Null(d.Admit);
        Assert.True(d.PausedByExpiry);
        Assert.Equal(Utc(10, 8), d.ExpiredThroughUtc);
        Assert.Equal(Utc(10, 9), d.NextOccurrenceAtUtc);
        Assert.Null(d.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
    }

    [Fact]
    public void CatchUpAll_admits_from_a_backlog_too_deep_to_walk()
    {
        // Twenty days of per-second occurrences are due, more than one evaluation may walk; CatchUpAll needs only the
        // cursor and the occurrence after it.
        var everySecond = new ScheduleTiming("* * * * * *", ScheduleExpressionKindCode.Cron, "UTC", null);

        var d = Evaluate(everySecond, Active(Utc(10, 5)), Utc(10, 5).AddDays(20), MisfireStrategyCode.CatchUpAll);

        Assert.Equal(new AdmittedOccurrence(Utc(10, 5), Utc(10, 5)), d.Admit);
        Assert.Equal(Utc(10, 5, 1), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(10, 5).AddDays(20), d.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, d.Status);
    }

    [Fact]
    public void A_schedule_in_error_stays_in_error_on_a_busy_slot_while_its_source_still_throws()
    {
        // A zone no host knows: the cron cannot be read. Parked as waiting it would lose the error, and the settlement
        // that woke it would find the failure all over again.
        var unknownZone = new ScheduleTiming("* * * * *", ScheduleExpressionKindCode.Cron, "Nowhere/Unknown", null);
        var inError = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.Failing);

        var d = Evaluate(unknownZone, inError, Utc(10, 6), capacity: AdmissionCapacity.Full);

        Assert.Equal(ScheduleEvaluationStatusCode.Failing, d.Status);
        Assert.NotNull(d.Error);
        Assert.Equal(Utc(10, 7), d.NextEvaluationAtUtc);
    }

    [Fact]
    public void A_schedule_in_error_whose_source_reads_again_parks_on_a_busy_slot_like_any_other()
    {
        var inError = new ScheduleCursor(Utc(10, 5), ScheduleStatusCode.Active, null, ScheduleEvaluationStatusCode.Failing);

        var d = Evaluate(EveryMinute, inError, Utc(10, 6), capacity: AdmissionCapacity.Full);

        Assert.Equal(ScheduleEvaluationStatusCode.WaitingForCapacity, d.Status);
        Assert.Null(d.Error);
    }

    [Fact]
    public void A_stored_occurrence_the_calendar_no_longer_produces_is_skipped_as_source_changed()
    {
        // The cursor names 10:05, but the calendar now produces only the tens of minutes, so 10:05 is decided without
        // work and the cursor moves to the first instant the calendar does produce, for the next pass to decide.
        var tenMinutes = new ScheduleTiming("ten-minutes", ScheduleExpressionKindCode.Calendar, "UTC", null);

        var d = Evaluate(tenMinutes, Active(Utc(10, 5)), Utc(10, 6), MisfireStrategyCode.CatchUpAll, calendar: new EveryTenMinutes());

        Assert.Null(d.Admit);
        Assert.True(d.SourceChanged);
        Assert.Equal((Utc(10, 5), Utc(10, 5)), (d.SkippedFromUtc, d.SkippedThroughUtc));
        Assert.Equal(Utc(10, 10), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(10, 10), d.NextEvaluationAtUtc);
    }

    [Theory]
    [InlineData(ScheduleStatusCode.Active)]
    [InlineData(ScheduleStatusCode.Paused)]
    public void A_resume_and_a_pauses_end_hold_for_the_pass_that_decides_a_cursor_the_source_moved(ScheduleStatusCode status)
    {
        // Resumed, or paused until 10:07, with the cursor on 10:05, which the calendar no longer produces, under a two-minute expiry that pauses.
        // The pass at 10:31 moves the cursor to 10:10; the pass after it decides 10:10 onward as the resume's first.
        var tenMinutes = new ScheduleTiming("ten-minutes", ScheduleExpressionKindCode.Calendar, "UTC", null);
        var resumed =
            status == ScheduleStatusCode.Active
                ? new ScheduleCursor(Utc(10, 5), status, null, ScheduleEvaluationStatusCode.Resumed)
                : new ScheduleCursor(Utc(10, 5), status, Utc(10, 7));
        var expiry = TimeSpan.FromMinutes(2);

        var moved = Evaluate(
            tenMinutes,
            resumed,
            Utc(10, 31),
            expireAfter: expiry,
            expireAction: ScheduleExpireActionCode.Pause,
            calendar: new EveryTenMinutes()
        );
        var atMoved = new ScheduleCursor(moved.NextOccurrenceAtUtc, ScheduleStatusCode.Active, null, moved.Status);
        var decided = Evaluate(
            tenMinutes,
            atMoved,
            Utc(10, 31),
            expireAfter: expiry,
            expireAction: ScheduleExpireActionCode.Pause,
            calendar: new EveryTenMinutes()
        );

        Assert.True(moved.SourceChanged);
        Assert.Equal(Utc(10, 10), moved.NextOccurrenceAtUtc);
        Assert.False(decided.PausedByExpiry);
        Assert.Equal((Utc(10, 10), Utc(10, 20)), (decided.ExpiredFromUtc, decided.ExpiredThroughUtc));
        Assert.Equal(new AdmittedOccurrence(Utc(10, 30), Utc(10, 30)), decided.Admit);
    }

    [Fact]
    public void A_cursor_the_source_moves_to_an_occurrence_already_due_is_evaluated_as_of_the_pass()
    {
        // The pass comes at 10:31, and the calendar's first instant after the stored 10:05 is 10:10, long due.
        var tenMinutes = new ScheduleTiming("ten-minutes", ScheduleExpressionKindCode.Calendar, "UTC", null);

        var d = Evaluate(tenMinutes, Active(Utc(10, 5)), Utc(10, 31), MisfireStrategyCode.CatchUpAll, calendar: new EveryTenMinutes());

        Assert.True(d.SourceChanged);
        Assert.Equal(Utc(10, 10), d.NextOccurrenceAtUtc);
        Assert.Equal(Utc(10, 31), d.NextEvaluationAtUtc);
    }

    private sealed class EveryTenMinutes : IActaCalendar
    {
        public DateTime? GetNextOccurrence(CalendarContext context)
        {
            var after = context.AfterUtc;
            var hour = new DateTime(after.Year, after.Month, after.Day, after.Hour, 0, 0, DateTimeKind.Utc);
            return hour.AddMinutes((after.Minute / 10 + 1) * 10);
        }
    }

    [Theory]
    [InlineData("5m", ScheduleExpressionKindCode.Interval)]
    [InlineData("PT5M", ScheduleExpressionKindCode.Interval)]
    [InlineData("p1d", ScheduleExpressionKindCode.Interval)]
    [InlineData("0 7 * * *", ScheduleExpressionKindCode.Cron)]
    [InlineData("0\t7\t*\t*\t*", ScheduleExpressionKindCode.Cron)]
    [InlineData("0 7\t* * *", ScheduleExpressionKindCode.Cron)]
    [InlineData("@daily", ScheduleExpressionKindCode.Cron)]
    public void One_token_starting_with_a_digit_or_p_is_an_interval_and_fields_part_at_any_whitespace(
        string expression,
        ScheduleExpressionKindCode kind
    )
    {
        Assert.Equal(kind, NextOccurrenceCalculator.InferKind(expression));
        if (kind == ScheduleExpressionKindCode.Cron)
        {
            var asked = new DateTime(2027, 3, 1, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal(
                NextOccurrenceCalculator.ParseCron(expression == "@daily" ? "@daily" : "0 7 * * *").GetNextOccurrence(asked),
                NextOccurrenceCalculator.ParseCron(expression).GetNextOccurrence(asked)
            );
        }
    }

    [Fact]
    public void An_interval_finer_than_a_millisecond_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => NextOccurrenceCalculator.ParseInterval("PT1.0000001S"));
        Assert.Equal(TimeSpan.FromMilliseconds(1500), NextOccurrenceCalculator.ParseInterval("PT1.5S"));
    }
}
