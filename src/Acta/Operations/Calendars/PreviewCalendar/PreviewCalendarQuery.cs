namespace Acta;

/// <summary>
/// <see cref="ICalendars.PreviewAsync"/>: the next instants or windows of one version, from <see cref="FromUtc"/>
/// (the database clock when null) in a zone (UTC when null), beside the current version's, and the schedules the
/// family binds with whether each holds an overdue occurrence.
/// </summary>
internal sealed class PreviewCalendarQuery
{
    public readonly CalendarLookup Calendar;
    public readonly long Version;
    public readonly DateTime? FromUtc;
    public readonly int Count;
    public readonly string? TimeZoneId;

    public PreviewCalendarQuery(CalendarLookup Calendar, long Version, DateTime? FromUtc, int Count, string? TimeZoneId)
    {
        this.Calendar = Calendar;
        this.Version = Version;
        this.FromUtc = FromUtc;
        this.Count = Count;
        this.TimeZoneId = TimeZoneId;
    }
}
