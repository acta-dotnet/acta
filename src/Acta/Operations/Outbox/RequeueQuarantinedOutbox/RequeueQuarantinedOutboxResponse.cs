namespace Acta;

/// <summary>The ids of the rows the requeue moved back to Pending.</summary>
internal readonly struct RequeueQuarantinedOutboxResponse
{
    public readonly IReadOnlyList<Guid> JobRefs;

    public RequeueQuarantinedOutboxResponse(IReadOnlyList<Guid> JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
