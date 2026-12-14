namespace Acta;

/// <summary>
/// What a deploy writes for a definition's schedules, against what is stored: a new schedule seeds from the
/// first occurrence after now; one whose timing fingerprint still matches keeps its cursor, paused or not; one whose
/// timing changed discards the old stream's undecided occurrences and seeds from the new timing (registration audits
/// the retime). A calendar name only has to resolve now, through <c>resolve</c>; nothing about
/// where it resolved is kept, since the name resolves afresh at every evaluation. A name that resolves to nothing
/// fails the start, naming the schedule. The slot's status is never part of the plan: admission moves slots.
/// </summary>
internal static class ScheduleRegistrationPlan
{
    public static IReadOnlyList<SlotSchedule> Plan(
        IReadOnlyList<ScheduleDescriptor> declared,
        IReadOnlyDictionary<string, StoredScheduleState> storedByName,
        DateTime nowUtc,
        Func<ScheduleTiming, ScheduleSource> resolve
    )
    {
        var schedules = new List<SlotSchedule>(declared.Count);
        foreach (var d in declared)
        {
            var timeZone = string.IsNullOrWhiteSpace(d.TimeZoneId) ? "UTC" : d.TimeZoneId;
            var stored = storedByName.GetValueOrDefault(d.ScheduleName);
            // An interval with a start steps on the start's grid on every deploy. Without one it keeps the anchor its first
            // registration set, so a redeploy never shifts its phase; a schedule that becomes an interval steps from this
            // start, in whole milliseconds, the finest instant every provider stores, so the anchor read back hashes the same.
            var firstAnchor = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerMillisecond, nowUtc.Kind);
            DateTime? anchor =
                d.ExpressionKind != ScheduleExpressionKindCode.Interval
                    ? null
                    : d.StartAtUtc
                        ?? (
                            stored?.ExpressionKind == ScheduleExpressionKindCode.Interval
                                ? stored.IntervalAnchorAtUtc ?? firstAnchor
                                : firstAnchor
                        );
            var timing = new ScheduleTiming(
                d.Expression,
                d.ExpressionKind,
                timeZone,
                anchor,
                d.AvailabilityCalendarName,
                d.StartAtUtc,
                d.EndBeforeUtc
            );
            var fingerprint = TimingFingerprint.Compute(timing);
            DateTime? next;
            try
            {
                var source = resolve(timing).Bound();
                next =
                    stored is not null && stored.TimingFingerprint == fingerprint
                        ? stored.NextOccurrenceAtUtc
                        : NextOccurrenceCalculator.Next(source, nowUtc);
            }
            catch (Exception ex) when (ex is InvalidOperationException or CalendarUnavailableException)
            {
                throw new InvalidOperationException($"Schedule '{d.ScheduleName}' of job '{d.JobName}' cannot register: {ex.Message}", ex);
            }

            schedules.Add(
                new SlotSchedule(
                    d.ScheduleName,
                    d.Expression,
                    timeZone,
                    d.MisfireStrategy,
                    d.ExpressionKind,
                    d.Description,
                    next,
                    anchor,
                    d.MaxOutstanding,
                    d.FullBehavior,
                    d.ExpireAfterSeconds,
                    d.ExpireAction == ScheduleExpireActionCode.Unspecified ? null : d.ExpireAction,
                    d.AvailabilityCalendarName,
                    d.StartAtUtc,
                    d.EndBeforeUtc
                )
            );
        }

        return schedules;
    }
}
