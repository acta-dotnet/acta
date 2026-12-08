namespace Acta;

/// <summary>A requeue of a source's quarantined rows to park; null <c>JobRefs</c> targets every one.</summary>
internal sealed class RequeueOutboxCommand
{
    public readonly string JobNamespace;
    public readonly IReadOnlyList<JobRef>? JobRefs;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public RequeueOutboxCommand(string JobNamespace, IReadOnlyList<JobRef>? JobRefs, string? ReasonMessage, string? Actor)
    {
        this.JobNamespace = JobNamespace;
        this.JobRefs = JobRefs;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
