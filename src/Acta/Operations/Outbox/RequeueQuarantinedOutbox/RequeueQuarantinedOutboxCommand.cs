namespace Acta;

/// <summary>
/// Operator requeue of Quarantined rows: back to Pending, immediately due, failure budget reset,
/// <c>failure_message</c> kept as evidence. A null <see cref="JobRefs"/> targets every quarantined row.
/// </summary>
internal sealed class RequeueQuarantinedOutboxCommand
{
    public readonly IReadOnlyList<Guid>? JobRefs;

    public RequeueQuarantinedOutboxCommand(IReadOnlyList<Guid>? JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
