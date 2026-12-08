namespace Acta.AspNetCore;

/// <summary>
/// Body of the outbox discard: the quarantined rows to delete, or all of them, and a reason. It takes exactly one of jobRefs
/// and all, and answers 400 for neither or both.
/// </summary>
internal sealed class DiscardOutboxRequest : IControlRequest
{
    /// <summary>The job refs of the quarantined rows to delete, at least one; leave it out when all is true.</summary>
    public IReadOnlyList<JobRef>? JobRefs { get; init; }

    /// <summary>True deletes every quarantined row of the namespace; leave it out, or false, when jobRefs names the rows.</summary>
    public bool All { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public DiscardOutboxRequest(IReadOnlyList<JobRef>? JobRefs = null, bool All = false, string? ReasonMessage = null)
    {
        this.JobRefs = JobRefs;
        this.All = All;
        this.ReasonMessage = ReasonMessage;
    }
}
