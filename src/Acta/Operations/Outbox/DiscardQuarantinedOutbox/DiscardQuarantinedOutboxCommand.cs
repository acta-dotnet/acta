namespace Acta;

/// <summary>
/// Operator discard of Quarantined rows: the rows are deleted; the returned ids become event evidence in
/// the ledger. A null <see cref="JobRefs"/> targets every quarantined row.
/// </summary>
internal sealed class DiscardQuarantinedOutboxCommand
{
    public readonly IReadOnlyList<Guid>? JobRefs;

    public DiscardQuarantinedOutboxCommand(IReadOnlyList<Guid>? JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
