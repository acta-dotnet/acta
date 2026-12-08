namespace Acta;

/// <summary>The job to restart, compare-and-set when <c>ExpectedVersion</c> is set.</summary>
internal sealed class RestartJobCommand
{
    public readonly JobLookup Job;
    public readonly string? ReasonMessage;
    public readonly string? Actor;
    public readonly long? ExpectedVersion;

    public RestartJobCommand(JobLookup Job, string? ReasonMessage, string? Actor, long? ExpectedVersion)
    {
        this.Job = Job;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
        this.ExpectedVersion = ExpectedVersion;
    }
}
