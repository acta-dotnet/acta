namespace Acta;

/// <summary>
/// One bound schedule as the publication read it: the versions the plan read, the first occurrence the candidate
/// gives, and the audit details of the retime and of the skipped overdue range, when there is one. A schedule the
/// plan leaves as it is carries no retime details: the apply only checks that it has not moved.
/// </summary>
internal sealed class PublishCalendarValues
{
    public readonly int ScheduleId;
    public readonly long ExpectedVersion;
    public readonly long ExpectedStateVersion;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly string? RetimedDetails;
    public readonly string? SkippedDetails;

    public PublishCalendarValues(
        int ScheduleId,
        long ExpectedVersion,
        long ExpectedStateVersion,
        DateTime? NextOccurrenceAtUtc,
        string? RetimedDetails,
        string? SkippedDetails
    )
    {
        this.ScheduleId = ScheduleId;
        this.ExpectedVersion = ExpectedVersion;
        this.ExpectedStateVersion = ExpectedStateVersion;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.RetimedDetails = RetimedDetails;
        this.SkippedDetails = SkippedDetails;
    }
}
