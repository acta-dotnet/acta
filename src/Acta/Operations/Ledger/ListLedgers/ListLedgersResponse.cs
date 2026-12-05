namespace Acta;

/// <summary>One page of the ledgers a host reaches.</summary>
/// <param name="NextCursor">Opaque cursor for the next page, or null on the final page.</param>
/// <param name="HasMore">Whether more ledgers exist beyond this page.</param>
/// <param name="PageSize">The effective page size after defaulting and clamping.</param>
/// <param name="Items">The page's items, at most pageSize of them.</param>
/// <param name="TotalCount">The number of ledgers the filter matches when the caller asks for the count, else null. The
/// HTTP route never counts them, so over HTTP it is always null.</param>
public sealed record ListLedgersResponse(
    IReadOnlyList<ListLedgersItem> Items,
    string? NextCursor,
    bool HasMore,
    int PageSize,
    long? TotalCount
) : IPagedResponse<ListLedgersItem>;
