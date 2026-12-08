namespace Acta;

/// <summary>
/// Every schedule that names the family, orphaned ones included: the family's namespace's for a local family, every
/// namespace's for a shared one in <c>sys</c>.
/// </summary>
internal sealed class ListCalendarSchedulesQuery
{
    public readonly int NamespaceId;
    public readonly string CalendarName;

    public ListCalendarSchedulesQuery(int NamespaceId, string CalendarName)
    {
        this.NamespaceId = NamespaceId;
        this.CalendarName = CalendarName;
    }
}
