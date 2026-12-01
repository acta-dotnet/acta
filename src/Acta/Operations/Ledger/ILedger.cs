namespace Acta;

/// <summary>
/// Cross-resource reads over the ledger: its audit trail, the aggregate health snapshot, and which ledger the database
/// is. Reached through <see cref="IJobs.Ledger"/>. The job reads and the job list stay on <see cref="IJobs"/>;
/// per-resource lists stay on their own domains.
/// </summary>
public interface ILedger
{
    /// <summary>List audit events newest first, optionally scoped to a job, lineage, namespace, or event code.</summary>
    Task<ListEventsResponse> ListEventsAsync(ListEventsQuery query, CancellationToken ct = default);

    /// <summary>One-shot dashboard health counters, optionally scoped to a namespace.</summary>
    Task<GetOverviewResponse> GetOverviewAsync(GetOverviewQuery query, CancellationToken ct = default);

    /// <summary>
    /// Which ledger this database is, or null when it had none, as before its first deploy, when this process read it.
    /// The process reads it once and answers the same after that, until a deploy from this process commits or a ref
    /// addressed to a name its copy does not answer to makes it read the row again.
    /// </summary>
    Task<GetLedgerResponse?> GetAsync(CancellationToken ct = default);

    /// <summary>
    /// The ledger this process holds, with no read: what <see cref="GetAsync"/> answers once the process has loaded the
    /// ledger or committed a deploy, and null before that. A started host has loaded it.
    /// </summary>
    GetLedgerResponse? Current { get; }
}
