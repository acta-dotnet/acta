namespace Acta;

/// <summary>The schedule a control verb addresses.</summary>
internal sealed class GetScheduleTargetQuery
{
    public readonly ScheduleLookup Schedule;

    public GetScheduleTargetQuery(ScheduleLookup Schedule)
    {
        this.Schedule = Schedule;
    }
}
