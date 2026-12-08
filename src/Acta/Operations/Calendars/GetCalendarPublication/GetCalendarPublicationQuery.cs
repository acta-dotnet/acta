namespace Acta;

/// <summary>The family rows a publication or preview needs: the current version and the one asked for, with their definitions.</summary>
internal sealed class GetCalendarPublicationQuery
{
    public readonly string JobNamespace;
    public readonly string CalendarName;
    public readonly long Version;

    public GetCalendarPublicationQuery(string JobNamespace, string CalendarName, long Version)
    {
        this.JobNamespace = JobNamespace;
        this.CalendarName = CalendarName;
        this.Version = Version;
    }
}
