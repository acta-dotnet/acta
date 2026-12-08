namespace Acta;

/// <summary>The schedule to preview, and how many upcoming occurrences to walk.</summary>
internal sealed class PreviewScheduleQuery
{
    public readonly ScheduleLookup Schedule;
    public readonly int Count;

    public PreviewScheduleQuery(ScheduleLookup Schedule, int Count)
    {
        this.Schedule = Schedule;
        this.Count = Count;
    }
}
