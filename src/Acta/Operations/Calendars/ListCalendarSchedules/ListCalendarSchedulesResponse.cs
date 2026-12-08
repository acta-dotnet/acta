namespace Acta;

internal sealed class ListCalendarSchedulesResponse
{
    public IReadOnlyList<DueSchedule> Schedules { get; init; }

    public ListCalendarSchedulesResponse(IReadOnlyList<DueSchedule> Schedules)
    {
        this.Schedules = Schedules;
    }
}
