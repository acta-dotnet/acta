namespace Acta.AspNetCore;

/// <summary>
/// The calendar screen in one response: the family's head with one version's definition, and the first page of its
/// versions and of the schedules naming it, each with its filter-wide count and the cursor its own route continues from.
/// </summary>
internal sealed class GetCalendarDetailResponse
{
    /// <summary>The calendar family's head.</summary>
    public GetCalendarResponse Calendar { get; init; }

    /// <summary>The first page of the family's versions.</summary>
    public ListCalendarVersionsResponse Versions { get; init; }

    /// <summary>The first page of the schedules that name the family.</summary>
    public ListCalendarDependentsResponse Dependents { get; init; }

    public GetCalendarDetailResponse(
        GetCalendarResponse Calendar,
        ListCalendarVersionsResponse Versions,
        ListCalendarDependentsResponse Dependents
    )
    {
        this.Calendar = Calendar;
        this.Versions = Versions;
        this.Dependents = Dependents;
    }

    /// <summary>The detail of <paramref name="calendar"/> showing <paramref name="version"/>, or null when the family or the version is missing.</summary>
    public static async Task<GetCalendarDetailResponse?> ComposeAsync(
        ICalendars calendars,
        CalendarLookup calendar,
        long? version,
        CancellationToken ct
    ) =>
        await calendars.GetAsync(calendar, version, ct) is { } head
            ? new GetCalendarDetailResponse(
                GetCalendarResponse.From(head),
                await calendars.ListVersionsAsync(new ListCalendarVersionsQuery(calendar, IncludeTotal: true), ct),
                await calendars.ListDependentsAsync(new ListCalendarDependentsQuery(calendar, IncludeTotal: true), ct)
            )
            : null;
}
