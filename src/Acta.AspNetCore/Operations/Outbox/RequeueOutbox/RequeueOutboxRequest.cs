namespace Acta.AspNetCore;

/// <summary>
/// Optional body of the outbox requeue: the quarantined rows to make deliverable again, and a reason. The relay's next pass
/// applies it and writes one event with the reason, the count of rows requeued and at most ten of their refs.
/// </summary>
internal sealed class RequeueOutboxRequest : IControlRequest
{
    /// <summary>
    /// The job refs of the quarantined rows to act on, at least one; omitted or null acts on every row of the namespace
    /// that is quarantined when the relay applies the command, which can be more rows than when it was sent.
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
