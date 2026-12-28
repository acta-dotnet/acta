namespace Acta;

/// <summary>The schedule to preview, the instant to walk from, the database clock when null, and how many occurrences.</summary>
internal sealed class PreviewScheduleQuery
{
    public readonly ScheduleLookup Schedule;
    public readonly DateTime? FromUtc;
    public readonly int Count;

    public PreviewScheduleQuery(ScheduleLookup Schedule, DateTime? FromUtc, int Count)
    {
        this.Schedule = Schedule;
        this.FromUtc = FromUtc;
        this.Count = Count;
    }
}
