namespace Acta;

/// <summary>Every member schedule of each slot with a schedule due for evaluation, in slot then name order.</summary>
internal sealed class ListDueSchedulesResponse
{
    public IReadOnlyList<DueSchedule> Schedules { get; init; }

    public ListDueSchedulesResponse(IReadOnlyList<DueSchedule> Schedules)
    {
        this.Schedules = Schedules;
    }
}
