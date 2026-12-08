namespace Acta;

/// <summary>One page of the ledgers a host reaches.</summary>
public sealed class ListLedgersResponse : IPagedResponse<ListLedgersItem>
{
    /// <summary>The page's items, at most pageSize of them.</summary>
    public IReadOnlyList<ListLedgersItem> Items { get; init; }

    /// <summary>Opaque cursor for the next page, or null on the final page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Whether more ledgers exist beyond this page.</summary>
    public bool HasMore { get; init; }

    /// <summary>The effective page size after defaulting and clamping.</summary>
    public int PageSize { get; init; }

    /// <summary>The number of ledgers the filter matches when the caller asks for the count, else null. The HTTP route never counts them, so over HTTP it is always null.</summary>
    public long? TotalCount { get; init; }

    public ListLedgersResponse(IReadOnlyList<ListLedgersItem> Items, string? NextCursor, bool HasMore, int PageSize, long? TotalCount)
    {
        this.Items = Items;
        this.NextCursor = NextCursor;
        this.HasMore = HasMore;
        this.PageSize = PageSize;
        this.TotalCount = TotalCount;
    }
}
