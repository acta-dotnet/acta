namespace Acta;

/// <summary>The job to move to <c>NextRunAtUtc</c>, now when null, compare-and-set when <c>ExpectedVersion</c> is set.</summary>
internal sealed class RescheduleJobCommand
{
    public readonly JobLookup Job;
    public readonly DateTime? NextRunAtUtc;
    public readonly string? ReasonMessage;
    public readonly string? Actor;
    public readonly long? ExpectedVersion;

    public RescheduleJobCommand(JobLookup Job, DateTime? NextRunAtUtc, string? ReasonMessage, string? Actor, long? ExpectedVersion)
    {
        this.Job = Job;
        this.NextRunAtUtc = NextRunAtUtc;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
        this.ExpectedVersion = ExpectedVersion;
    }
}
