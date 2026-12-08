namespace Acta;

/// <summary>The executing parent attempt and specific child latch names to preload before joining a child group.</summary>
internal sealed class ListJobChildLatchesQuery
{
    public readonly ExecutionFence Fence;
    public readonly IReadOnlyList<string> Names;

    public ListJobChildLatchesQuery(ExecutionFence Fence, IReadOnlyList<string> Names)
    {
        this.Fence = Fence;
        this.Names = Names;
    }
}
