namespace Acta;

/// <summary><see cref="ILedger"/>, one line per operation.</summary>
internal sealed class LedgerOperations(
    ListEventsHandler listEvents,
    GetOverviewHandler getOverview,
    GetLedgerHandler getLedger,
    ListLedgersHandler listLedgers,
    RegisterLedgerHandler registerLedger,
    LedgerRegistry registry
) : ILedger
{
    public Task<ListEventsResponse> ListEventsAsync(ListEventsQuery? query = null, CancellationToken ct = default) =>
        listEvents.HandleAsync(query ?? new ListEventsQuery(), ct);

    public Task<GetOverviewResponse> GetOverviewAsync(GetOverviewQuery? query = null, CancellationToken ct = default) =>
        getOverview.HandleAsync(query ?? new GetOverviewQuery(), ct);

    public Task<GetLedgerResponse?> GetAsync(CancellationToken ct = default) => getLedger.HandleAsync(new GetLedgerQuery(null), ct);

    public Task<ListLedgersResponse> ListAsync(ListLedgersQuery? query = null, CancellationToken ct = default) =>
        listLedgers.HandleAsync(query ?? new ListLedgersQuery(), ct);

    public GetLedgerResponse? Current => registry.Current?.Ledger;

    /// <summary>
    /// Inside a deploy's transaction: adds the ledger row a database without one gets, or names an unnamed ledger, and
    /// answers the row before and after.
    /// </summary>
    internal Task<RegisterLedgerResponse> RegisterLedgerAsync(RegisterLedgerCommand command, CancellationToken ct) =>
        registerLedger.HandleAsync(command, ct);

    /// <inheritdoc cref="GetLedgerHandler.FindAsync"/>
    internal Task<GetLedgerResponse?> FindAsync(string name, CancellationToken ct) => getLedger.FindAsync(name, ct);

    internal ValueTask CheckAsync(JobRef job, CancellationToken ct) => getLedger.CheckAsync(job, ct);

    /// <inheritdoc cref="GetLedgerHandler.CheckPeerAsync"/>
    internal Task CheckPeerAsync(string name, CancellationToken ct) => getLedger.CheckPeerAsync(name, ct);
}
