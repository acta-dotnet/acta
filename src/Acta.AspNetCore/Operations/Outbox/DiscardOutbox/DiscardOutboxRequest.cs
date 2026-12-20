namespace Acta.AspNetCore;

/// <summary>
/// Body of the outbox discard: the quarantined rows to delete, or all of them, and a reason. It takes exactly one of jobRefs
/// and all, and answers 400 for neither or both. The relay's next pass deletes the rows and writes one event with the
/// reason, the count of rows deleted and at most ten of their refs.
/// </summary>
internal sealed class DiscardOutboxRequest : IControlRequest
{
    /// <summary>The job refs of the quarantined rows to delete, at least one; leave it out when all is true.</summary>
    public IReadOnlyList<JobRef>? JobRefs { get; init; }

    /// <summary>
    /// True deletes every row of the namespace that is quarantined when the relay applies the command, which can be more
    /// rows than when it was sent; leave it out, or false, when jobRefs names the rows.
    /// </summary>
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
