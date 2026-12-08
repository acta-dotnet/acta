namespace Acta;

/// <summary>
/// The schedule a control verb addresses: its ids, its slot (null for a per-occurrence definition), its namespace's
/// status, the database clock the verb decides at, its lifecycle and cursor at the row version read, its timing with
/// the calendars it binds, and the capacity a trigger charges against at the state version read.
/// </summary>
internal sealed class GetScheduleTargetResponse
{
    public readonly int ScheduleId;
    public readonly long? JobId;
    public readonly int NamespaceId;
    public readonly NamespaceStatusCode NamespaceStatus;
    public readonly DateTime NowUtc;
    public readonly string ScheduleName;
    public readonly ScheduleStatusCode Status;
    public readonly DateTime? PausedUntilUtc;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly long Version;
    public readonly int MaxOutstanding;
    public readonly int OutstandingCount;
    public readonly long StateVersion;
    public readonly ScheduleTiming Timing;
    public readonly TenantStatusCode? TenantStatus;

    public GetScheduleTargetResponse(
        int ScheduleId,
        long? JobId,
        int NamespaceId,
        NamespaceStatusCode NamespaceStatus,
        DateTime NowUtc,
        string ScheduleName,
        ScheduleStatusCode Status,
        DateTime? PausedUntilUtc,
        DateTime? NextOccurrenceAtUtc,
        long Version,
        int MaxOutstanding,
        int OutstandingCount,
        long StateVersion,
        ScheduleTiming Timing,
        TenantStatusCode? TenantStatus = null
    )
    {
        this.ScheduleId = ScheduleId;
        this.JobId = JobId;
        this.NamespaceId = NamespaceId;
        this.NamespaceStatus = NamespaceStatus;
        this.NowUtc = NowUtc;
        this.ScheduleName = ScheduleName;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.Version = Version;
        this.MaxOutstanding = MaxOutstanding;
        this.OutstandingCount = OutstandingCount;
        this.StateVersion = StateVersion;
        this.Timing = Timing;
        this.TenantStatus = TenantStatus;
    }
}
