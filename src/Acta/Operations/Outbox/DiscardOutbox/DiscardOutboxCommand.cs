namespace Acta;

/// <summary>A discard of a source's quarantined rows to park: the rows <c>JobRefs</c> names, or every one when <c>All</c> is set.</summary>
internal sealed class DiscardOutboxCommand
{
    public readonly string JobNamespace;
    public readonly IReadOnlyList<JobRef>? JobRefs;
    public readonly bool All;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public DiscardOutboxCommand(string JobNamespace, IReadOnlyList<JobRef>? JobRefs, bool All, string? ReasonMessage, string? Actor)
    {
        this.JobNamespace = JobNamespace;
        this.JobRefs = JobRefs;
        this.All = All;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
