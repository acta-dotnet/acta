namespace Acta;

/// <summary>
/// A forecast of a schedule's next fire instants, walked from the database clock over the stored schedule's expression, time zone,
/// and calendars; no cursor is read or moved, and a paused schedule previews as if it were active. nextOccurrencesUtc is strictly
/// increasing and is shorter than asked when the expression runs out.
/// </summary>
public sealed class PreviewScheduleResponse
{
    /// <summary>The cron expression, the interval such as 5m or PT5M, or the calendar's name.</summary>
    public string Expression { get; init; }

    /// <summary>The IANA time zone the schedule's expression is evaluated in.</summary>
    public string TimeZoneId { get; init; }

    /// <summary>The schedule's next occurrences, in UTC, soonest first.</summary>
    public IReadOnlyList<DateTime> NextOccurrencesUtc { get; init; }

    public PreviewScheduleResponse(string Expression, string TimeZoneId, IReadOnlyList<DateTime> NextOccurrencesUtc)
    {
        this.Expression = Expression;
        this.TimeZoneId = TimeZoneId;
        this.NextOccurrencesUtc = NextOccurrencesUtc;
    }
}
