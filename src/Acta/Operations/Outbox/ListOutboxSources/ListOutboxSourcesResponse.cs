namespace Acta;

/// <summary>One page of outbox sources.</summary>
public sealed class ListOutboxSourcesResponse : IPagedResponse<ListOutboxSourcesItem>
{
    /// <summary>The page's items, at most pageSize of them.</summary>
    public IReadOnlyList<ListOutboxSourcesItem> Items { get; init; }

    /// <summary>Opaque cursor for the next page, or null on the final page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Whether more relay sources exist beyond this page.</summary>
    public bool HasMore { get; init; }

    /// <summary>The effective page size after defaulting and clamping.</summary>
    public int PageSize { get; init; }

    /// <summary>Always null: the sources list does not count its matches.</summary>
    public long? TotalCount { get; init; }

    public ListOutboxSourcesResponse(
        IReadOnlyList<ListOutboxSourcesItem> Items,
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
