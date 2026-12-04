namespace Acta;

/// <summary>
/// Filter and paging for <see cref="ILedger.ListAsync"/>; the host's own ledger comes first, then the others by name
/// ascending. <c>LedgerName</c> matches the one ledger of exactly that name; <c>PageSize</c> null defaults to 50 and
/// clamps at 100; <c>Cursor</c> is the previous page's <see cref="IPagedResponse{T}.NextCursor"/>.
/// </summary>
public sealed record ListLedgersQuery(string? LedgerName = null, int? PageSize = null, string? Cursor = null, bool IncludeTotal = false);
