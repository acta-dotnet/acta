namespace Acta;

/// <summary>The Quarantined rows of one keyset read, ordered by job ref.</summary>
internal readonly struct ListQuarantinedOutboxRowsResponse
{
    public IReadOnlyList<ListQuarantinedOutboxItem> Items { get; init; }

    public ListQuarantinedOutboxRowsResponse(IReadOnlyList<ListQuarantinedOutboxItem> Items)
    {
        this.Items = Items;
    }
}
