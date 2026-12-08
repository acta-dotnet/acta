namespace Acta;

/// <summary>One page of a calendar family's dependents: the schedules naming the family, by path then binding.</summary>
public sealed class ListCalendarDependentsResponse : IPagedResponse<ListCalendarDependentsItem>
{
    /// <summary>The page's items, at most pageSize of them.</summary>
    public IReadOnlyList<ListCalendarDependentsItem> Items { get; init; }

    /// <summary>The cursor to pass back for the next page; null on the last page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Whether more items exist beyond this page.</summary>
    public bool HasMore { get; init; }

    /// <summary>The page size the server used, after defaulting and clamping.</summary>
    public int PageSize { get; init; }

    /// <summary>The number of rows the filter matches; null unless the request set includeTotal.</summary>
    public long? TotalCount { get; init; }

    public ListCalendarDependentsResponse(
        IReadOnlyList<ListCalendarDependentsItem> Items,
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
