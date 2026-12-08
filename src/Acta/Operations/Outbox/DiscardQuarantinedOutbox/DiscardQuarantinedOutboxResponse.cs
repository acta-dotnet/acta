namespace Acta;

/// <summary>The ids of the rows the discard deleted.</summary>
internal readonly struct DiscardQuarantinedOutboxResponse
{
    public readonly IReadOnlyList<Guid> JobRefs;

    public DiscardQuarantinedOutboxResponse(IReadOnlyList<Guid> JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
