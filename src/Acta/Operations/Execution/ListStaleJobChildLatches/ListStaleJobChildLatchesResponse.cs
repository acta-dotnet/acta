namespace Acta;

/// <summary>The Pending child latches whose child is already terminal or gone.</summary>
internal sealed class ListStaleJobChildLatchesResponse
{
    public IReadOnlyList<ListStaleJobChildLatchesItem> Latches { get; init; }

    public ListStaleJobChildLatchesResponse(IReadOnlyList<ListStaleJobChildLatchesItem> Latches)
    {
        this.Latches = Latches;
    }
}
