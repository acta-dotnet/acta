namespace Acta;

/// <summary>One page of a job's checkpoints, by kind, then name.</summary>
public sealed class ListJobCheckpointsResponse : IPagedResponse<ListJobCheckpointsItem>
{
    /// <summary>The page's items, at most pageSize of them.</summary>
    public IReadOnlyList<ListJobCheckpointsItem> Items { get; init; }

    /// <summary>The cursor to pass back for the next page; null on the last page.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Whether more items exist beyond this page.</summary>
    public bool HasMore { get; init; }

    /// <summary>The page size the server used, after defaulting and clamping.</summary>
    public int PageSize { get; init; }

    /// <summary>The number of rows the filter matches; null unless the request set includeTotal.</summary>
    public long? TotalCount { get; init; }

    public ListJobCheckpointsResponse(
        IReadOnlyList<ListJobCheckpointsItem> Items,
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
