namespace Acta;

/// <summary>
/// External-outbox domain: the operator surface over the producer-owned staging tables that
/// <c>sys.outbox</c> relays into the ledger. Reads compose from each namespace's relay job (sources) or
/// from the source database itself (quarantine listing, host-local); the control verbs park durable
/// commands on the relay job's signal inbox, applied by the next relay pass. Reached through
/// <see cref="IJobs.Outbox"/>.
/// </summary>
public interface IOutbox
{
    /// <summary>Lists the relay sources: one item per namespace whose <c>sys.outbox</c> job exists, composed cross-peer from that job's <c>outbox-status</c> variable (any host with ledger access can serve it). A namespace whose relay job has produced no successful tick yet reports a null <see cref="ListOutboxSourcesItem.LastTickAtUtc"/> and null counters. Paging follows the namespace catalog; a <see cref="ListOutboxSourcesQuery.JobNamespace"/> filter returns at most one item.</summary>
    Task<ListOutboxSourcesResponse> ListSourcesAsync(ListOutboxSourcesQuery? query = null, CancellationToken ct = default);

    /// <summary>Lists a source's Quarantined rows (identity and failure evidence, never the payload), ordered by job ref. This read opens the producer's source database, so it works only on a host that registered the namespace's relay via <c>AddOutboxRelay</c>; elsewhere it throws <see cref="OutboxSourceNotLocalException"/>. Use <see cref="ListOutboxSourcesItem.IsLocal"/> to discover where the listing can run.</summary>
    Task<ListQuarantinedOutboxResponse> ListQuarantinedAsync(ListQuarantinedOutboxQuery query, CancellationToken ct = default);

    /// <summary>Requeues Quarantined rows of <paramref name="jobNamespace"/>'s source: back to Pending, immediately due, failure budget reset. Named <paramref name="jobRefs"/> bound the command to those rows; null targets every row quarantined when the pass applies it, which can be more rows than when the call was made. The command parks on the relay job's bounded signal inbox and the next relay pass applies it, writing one audit event that holds <paramref name="reasonMessage"/>, the count of the rows it changed and at most ten of their refs; any peer can park, no source registration needed. Accepted means parked, with application owed to that pass; a pending unapplied command of the same verb is Rejected carrying its park instant; a namespace without a <c>sys.outbox</c> job is NotFound. One ref addressed to another ledger throws <see cref="LedgerMismatchException"/> and parks nothing.</summary>
    Task<RequeueOutboxResponse> RequeueAsync(
        string jobNamespace,
        IReadOnlyList<JobRef>? jobRefs = null,
        string? reasonMessage = null,
        CancellationToken ct = default
    );

    /// <summary>Discards Quarantined rows of <paramref name="jobNamespace"/>'s source: the rows are deleted from the staging table, payloads included. A discard names its rows or says all of them: pass <paramref name="jobRefs"/> with at least one ref, or <paramref name="all"/> true for every row quarantined when the pass applies it, exactly one, or it throws <see cref="ArgumentException"/> and parks nothing. Parking, application, auditing, and outcomes follow <see cref="RequeueAsync"/> exactly.</summary>
    Task<DiscardOutboxResponse> DiscardAsync(
        string jobNamespace,
        IReadOnlyList<JobRef>? jobRefs = null,
        bool all = false,
        string? reasonMessage = null,
        CancellationToken ct = default
    );
}
