namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ILedger"/> with no events: the event list is empty, the overview is a fixed set of counters, and no ledger
/// is held until a test sets <see cref="Current"/>. The event list records the query it was bound to.
/// </summary>
internal sealed class FakeLedger : ILedger
{
    public FakeLedger()
    {
        ListEvents = (query, _) =>
        {
            LastEventsQuery = query;
            return Task.FromResult(new ListEventsResponse([], null, false, 50, query.IncludeTotal ? 0L : null));
        };
        GetOverview = static (query, _) => Task.FromResult(Overview(query));
    }

    public ListEventsQuery? LastEventsQuery { get; private set; }

    public Func<ListEventsQuery, CancellationToken, Task<ListEventsResponse>> ListEvents { get; set; }

    public Func<GetOverviewQuery, CancellationToken, Task<GetOverviewResponse>> GetOverview { get; set; }

    public GetLedgerResponse? Current { get; set; }

    Task<ListEventsResponse> ILedger.ListEventsAsync(ListEventsQuery query, CancellationToken ct) => ListEvents(query, ct);

    Task<GetOverviewResponse> ILedger.GetOverviewAsync(GetOverviewQuery query, CancellationToken ct) => GetOverview(query, ct);

    Task<GetLedgerResponse?> ILedger.GetAsync(CancellationToken ct) => Task.FromResult<GetLedgerResponse?>(null);

    Task<ListLedgersResponse> ILedger.ListAsync(ListLedgersQuery query, CancellationToken ct) =>
        Task.FromResult(new ListLedgersResponse([new(Current?.LedgerName, IsHome: true, ApiUrl: null)], null, false, 50, null));

    private static GetOverviewResponse Overview(GetOverviewQuery query) =>
        query.JobNamespace is not null && query.JobNamespace.Any(ch => !char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
            ? throw new InvalidQueryException("JobNamespace must be a kebab-case identifier.")
            : new GetOverviewResponse(3, 120, 1, 2, 4, 1, 1, 2, 5, 8, 90);
}
