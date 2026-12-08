namespace Acta;

/// <summary>The job whose next claim takes <c>Priority</c>, compare-and-set when <c>ExpectedVersion</c> is set.</summary>
internal sealed class ReprioritizeJobCommand
{
    public readonly JobLookup Job;
    public readonly JobPriorityCode Priority;
    public readonly string? ReasonMessage;
    public readonly string? Actor;
    public readonly long? ExpectedVersion;

    public ReprioritizeJobCommand(JobLookup Job, JobPriorityCode Priority, string? ReasonMessage, string? Actor, long? ExpectedVersion)
    {
        this.Job = Job;
        this.Priority = Priority;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
        this.ExpectedVersion = ExpectedVersion;
    }
}
