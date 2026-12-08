namespace Acta.AspNetCore;

/// <summary>
/// Optional body of the outbox requeue: the quarantined rows to make deliverable again, and a reason. Without jobRefs it acts on every
/// quarantined row of the namespace.
/// </summary>
internal sealed class RequeueOutboxRequest : IControlRequest
{
    /// <summary>
    /// The job refs of the quarantined rows to act on, at least one; omitted or null acts on every quarantined row of the
    /// namespace.
    /// </summary>
    public IReadOnlyList<JobRef>? JobRefs { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public RequeueOutboxRequest(IReadOnlyList<JobRef>? JobRefs = null, string? ReasonMessage = null)
    {
        this.JobRefs = JobRefs;
        this.ReasonMessage = ReasonMessage;
    }
}
