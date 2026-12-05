namespace Acta;

/// <summary>
/// <see cref="ILedger.ListAsync"/>: the host's own ledger, then its <c>AddLedger</c> lines by name; on a hub, its lines
/// alone. It runs no SQL of its own, and the list is the host's whichever ledger it is asked through. A name that neither the host's copy nor a
/// line answers to makes a host whose copy has no name read its row again once, so a host that loaded before its ledger
/// was named learns the name here.
/// </summary>
internal sealed class ListLedgersHandler(PeerLedgers peers)
{
    public async Task<ListLedgersResponse> HandleAsync(ListLedgersQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var paging = Paging.Start(
            "ListLedgers",
            "home first, name asc",
            [CursorKeyKind.Text],
            query.Cursor,
            query.PageSize,
            [("name", query.LedgerName)]
        );
        var after = (string?)paging.After?[0];
        var ledgers = await MatchAsync(query.LedgerName, ct);
        var rows = ledgers.Where(ledger => after is null || string.CompareOrdinal(Key(ledger), after) > 0).Take(paging.Fetch).ToList();
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(
            rows,
            query.IncludeTotal ? ledgers.Count : null,
            static ledger => [Key(ledger)]
        );
        return new ListLedgersResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }

    private async Task<List<ListLedgersItem>> MatchAsync(string? name, CancellationToken ct)
    {
        if (name is null)
        {
            var lines = peers.Lines.Values.OrderBy(line => line.Name, StringComparer.Ordinal).Select(Line);
            return peers.Hub ? [.. lines] : [Home(await peers.Home.GetAsync(ct)), .. lines];
        }

        // The host's own name is its own ledger, even where a line was given the same name. A line is asked before the
        // row is read again, and only a ledger name can be the row's, so no other text costs a read.
        if (peers.Home.Current is { } held && held.LedgerName == name)
        {
            return [Home(held)];
        }

        return peers.Lines.TryGetValue(name, out var line) ? [Line(line)]
            : !peers.Hub && NameSyntax.IsLedgerName(name) && await peers.Home.FindAsync(name, ct) is { } named ? [Home(named)]
            : [];
    }

    private static ListLedgersItem Home(GetLedgerResponse? ledger) => new(ledger?.LedgerName, IsHome: true, ApiUrl: null);

    private static ListLedgersItem Line(LedgerBuilder line) => new(line.Name, IsHome: false, line.ApiUrl);

    // The sort key: the empty text sorts the host's own ledger before every name.
    private static string Key(ListLedgersItem ledger) => ledger.IsHome ? "" : ledger.LedgerName!;
}
