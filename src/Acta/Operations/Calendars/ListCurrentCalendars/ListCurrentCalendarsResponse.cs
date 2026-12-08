namespace Acta;

/// <summary>The namespace's current calendars by name, one per family that has a Published version.</summary>
internal sealed class ListCurrentCalendarsResponse
{
    public IReadOnlyList<ListCurrentCalendarsItem> Calendars { get; init; }

    public ListCurrentCalendarsResponse(IReadOnlyList<ListCurrentCalendarsItem> Calendars)
    {
        this.Calendars = Calendars;
    }
}
