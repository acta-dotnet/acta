namespace Acta;

/// <summary>One page of definitions.</summary>
public sealed class ListDefinitionsResponse : IPagedResponse<ListDefinitionsItem>
{
    /// <summary>The page's items, at most pageSize of them.</summary>
    public IReadOnlyList<ListDefinitionsItem> Items { get; init; }

    /// <summary>Opaque cursor for the next page, or null on the final page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Whether more definitions exist beyond this page.</summary>
    public bool HasMore { get; init; }

    /// <summary>The effective page size after defaulting and clamping.</summary>
    public int PageSize { get; init; }

    /// <summary>The number of rows the filter matches; null unless the request set includeTotal.</summary>
    public long? TotalCount { get; init; }

    public ListDefinitionsResponse(
        IReadOnlyList<ListDefinitionsItem> Items,
        string? NextCursor,
        bool HasMore,
        int PageSize,
        long? TotalCount
    )
    {
        this.Items = Items;
        this.NextCursor = NextCursor;
        this.HasMore = HasMore;
        this.PageSize = PageSize;
        this.TotalCount = TotalCount;
    }
}
