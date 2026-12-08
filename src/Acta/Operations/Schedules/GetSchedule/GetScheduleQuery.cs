namespace Acta;

/// <summary>One schedule by its path.</summary>
internal sealed class GetScheduleQuery
{
    public readonly ScheduleLookup Schedule;

    public GetScheduleQuery(ScheduleLookup Schedule)
    {
        this.Schedule = Schedule;
    }
}
