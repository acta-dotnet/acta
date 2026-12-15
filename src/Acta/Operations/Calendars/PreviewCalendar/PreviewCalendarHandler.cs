namespace Acta;

/// <summary>Compiles the version and the current one and walks each from the same instant; no cursor is read or written.</summary>
internal sealed class PreviewCalendarHandler(
    IActaClock clock,
    GetCalendarPublicationHandler family,
    ListCalendarSchedulesHandler dependents
)
{
    /// <summary>The bound schedules a preview lists, overdue ones first; <see cref="ICalendars.ListDependentsAsync"/> pages them all.</summary>
    internal const int ScheduleLimit = 100;

    public async Task<PreviewCalendarResponse?> HandleAsync(PreviewCalendarQuery query, CancellationToken ct)
    {
        var (jobNamespace, calendarName) = CalendarControl.Names(query.Calendar);
        string? timeZoneId = null;
        if (!string.IsNullOrWhiteSpace(query.TimeZoneId))
        {
            timeZoneId = query.TimeZoneId.Trim();
            if (!TimeZoneSyntax.IsValidIanaOrUtc(timeZoneId))
            {
                throw new ArgumentException(
                    $"TimeZoneId '{query.TimeZoneId}' is not a valid IANA time-zone id. Use \"UTC\" or an IANA zone id such as \"Europe/Ljubljana\".",
                    nameof(query)
                );
            }
        }
        var zone = NextOccurrenceCalculator.ResolveTimeZone(timeZoneId);
        var publication = await family.HandleAsync(new GetCalendarPublicationQuery(jobNamespace, calendarName, query.Version), ct);
        if (publication.Candidate is not { } version)
        {
            return null;
        }

        var now = await clock.GetUtcNowAsync(ct);
        var from = DateTime.SpecifyKind(query.FromUtc ?? now, DateTimeKind.Utc);
        var count = Math.Clamp(query.Count, 1, NextOccurrenceCalculator.MaxWalk);
        var compiled = Compile(version);
        var compiledCurrent = publication.Current is null ? null : Compile(publication.Current);
        var bound = (await dependents.HandleAsync(new ListCalendarSchedulesQuery(version.NamespaceId, calendarName), ct)).Schedules;
        var schedules = bound
            .Select(s => new PreviewCalendarItem(
                s.NamespaceName,
                s.DefinitionName,
                s.ScheduleName,
                version.Role,
                s.Status,
                s.Status != ScheduleStatus.Orphaned && s.NextOccurrenceAtUtc is { } due && due <= now
            ))
            .OrderByDescending(static item => item.Overdue)
            .ToList();
        return new PreviewCalendarResponse(
            version.Role,
            version.Version,
            publication.Current?.Version,
            ScheduleEvaluator.Preview(() => Occurrences(compiled.Calendar, calendarName, timeZoneId, from, count)),
            ScheduleEvaluator.Preview(() => Occurrences(compiledCurrent?.Calendar, calendarName, timeZoneId, from, count)),
            ScheduleEvaluator.Preview(() => Windows(compiled.Availability, from, zone, count)),
            ScheduleEvaluator.Preview(() => Windows(compiledCurrent?.Availability, from, zone, count)),
            [.. schedules.Take(ScheduleLimit)],
            schedules.Count,
            schedules.Count(static item => item.Overdue)
        );
    }

    // A stored version this host cannot compile, a zone it does not know for one, is an evaluation failure of the preview.
    private static CompiledCalendar Compile(FamilyVersion row)
    {
        try
        {
            return CalendarDefinition.Compile(row.Role, row.Definition);
        }
        catch (CalendarDefinitionException ex)
        {
            throw new ScheduleEvaluationException(
                $"Version {row.Version} does not compile on this host: {string.Join(" ", ex.Problems)}",
                ex
            );
        }
    }

    /// <summary>The calendar walked as a schedule bound to it alone would be, under the calculator's contract checks.</summary>
    private static IReadOnlyList<DateTime> Occurrences(
        IActaCalendar? calendar,
        string calendarName,
        string? timeZoneId,
        DateTime from,
        int count
    ) =>
        calendar is null
            ? []
            : NextOccurrenceCalculator.Walk(
                new ScheduleSource(new ScheduleTiming(calendarName, ScheduleExpressionKind.Calendar, timeZoneId, null), calendar, null),
                from,
                count
            );

    private static List<CalendarWindow> Windows(IActaAvailabilityCalendar? availability, DateTime from, TimeZoneInfo zone, int count)
    {
        var windows = new List<CalendarWindow>();
        var at = from;
        while (
            availability is not null && windows.Count < count && availability.GetWindowAtOrAfter(new AvailabilityContext(at, zone)) is { } w
        )
        {
            windows.Add(w);
            if (w.EndUtc is not { } end)
            {
                break;
            }

            at = end;
        }

        return windows;
    }
}
