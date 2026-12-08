namespace Acta;

/// <summary>The id filter of an operator command; null targets every quarantined row.</summary>
internal sealed class ListQuarantinedOutboxIdsQuery
{
    public readonly IReadOnlyList<Guid>? JobRefs;

    public ListQuarantinedOutboxIdsQuery(IReadOnlyList<Guid>? JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
