namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ILedger"/> with no events: the event list is empty, the overview is a fixed set of counters, and no ledger
/// is held until a test sets <see cref="Current"/>. The event list records the query it was bound to. The ledger list is
/// the held ledger, then each of <see cref="Lines"/>; with <see cref="Hub"/>, the lines alone.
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

    Task<ListEventsResponse> ILedger.ListEventsAsync(ListEventsQuery? query, CancellationToken ct) =>
        ListEvents(query ?? new ListEventsQuery(), ct);

    Task<GetOverviewResponse> ILedger.GetOverviewAsync(GetOverviewQuery? query, CancellationToken ct) =>
        GetOverview(query ?? new GetOverviewQuery(), ct);

    Task<GetLedgerResponse?> ILedger.GetAsync(CancellationToken ct) => Task.FromResult<GetLedgerResponse?>(null);

    /// <summary>Whether the host is a hub, which lists no ledger of its own.</summary>
    public bool Hub { get; set; }

    /// <summary>The other ledgers this host has a line for, by name: the line's API URL, or null for one it reaches by its database.</summary>
    public SortedDictionary<string, string?> Lines { get; } = new(StringComparer.Ordinal);

    Task<ListLedgersResponse> ILedger.ListAsync(ListLedgersQuery? query, CancellationToken ct)
    {
        var effective = query ?? new ListLedgersQuery();
        ListLedgersItem[] all =
        [
            new(Current?.LedgerName, IsHome: true, ApiUrl: null),
            .. Lines.Select(line => new ListLedgersItem(line.Key, IsHome: false, line.Value)),
        ];
        var items = all.Skip(Hub ? 1 : 0).Where(item => effective.LedgerName is null || item.LedgerName == effective.LedgerName).ToList();
        return Task.FromResult(new ListLedgersResponse(items, null, false, 50, null));
    }

    private static GetOverviewResponse Overview(GetOverviewQuery query) =>
        query.JobNamespace is not null && query.JobNamespace.Any(ch => !char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
            ? throw new InvalidQueryException("JobNamespace must be a kebab-case identifier.")
            : new GetOverviewResponse(3, 120, 1, 2, 4, 1, 1, 2, 5, 8, 90);
}
