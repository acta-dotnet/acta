namespace Acta;

/// <summary><see cref="ILedger"/>, one line per operation.</summary>
internal sealed class LedgerOperations(
    ListJobsHandler listJobs,
    ListEventsHandler listEvents,
    GetOverviewHandler getOverview,
    GetLedgerHandler getLedger,
    RegisterLedgerHandler registerLedger,
    LedgerRegistry registry
) : ILedger
{
    public Task<ListJobsResponse> ListJobsAsync(ListJobsQuery query, CancellationToken ct = default) => listJobs.HandleAsync(query, ct);

    public Task<ListEventsResponse> ListEventsAsync(ListEventsQuery query, CancellationToken ct = default) =>
        listEvents.HandleAsync(query, ct);

    public Task<GetOverviewResponse> GetOverviewAsync(GetOverviewQuery query, CancellationToken ct = default) =>
        getOverview.HandleAsync(query, ct);

    public Task<GetLedgerResponse?> GetAsync(CancellationToken ct = default) => getLedger.HandleAsync(new GetLedgerQuery(null), ct);

    public GetLedgerResponse? Current => registry.Current?.Ledger;

    /// <summary>
    /// Inside a deploy's transaction: adds the ledger row a database without one gets, or names an unnamed ledger, and
    /// answers the row before and after.
    /// </summary>
    internal Task<RegisterLedgerResponse> RegisterLedgerAsync(RegisterLedgerCommand command, CancellationToken ct) =>
        registerLedger.HandleAsync(command, ct);
}
