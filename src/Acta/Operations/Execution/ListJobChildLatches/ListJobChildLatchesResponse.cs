namespace Acta;

/// <summary>Every child-outcome latch on the parent job that is already Set.</summary>
internal sealed class ListJobChildLatchesResponse
{
    public IReadOnlyList<ListJobChildLatchesItem> Latches { get; init; }

    public ListJobChildLatchesResponse(IReadOnlyList<ListJobChildLatchesItem> Latches)
    {
        this.Latches = Latches;
    }
}
