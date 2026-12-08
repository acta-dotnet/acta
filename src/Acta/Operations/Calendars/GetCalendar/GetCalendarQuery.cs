namespace Acta;

/// <summary>The family to read, and the version whose definition to show; null shows the current one, else the latest.</summary>
internal sealed class GetCalendarQuery
{
    public readonly CalendarLookup Calendar;
    public readonly long? Version;

    public GetCalendarQuery(CalendarLookup Calendar, long? Version)
    {
        this.Calendar = Calendar;
        this.Version = Version;
    }
}
