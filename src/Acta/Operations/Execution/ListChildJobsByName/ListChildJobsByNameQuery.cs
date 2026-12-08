namespace Acta;

/// <summary>The parent whose children to find, and the names to find them by.</summary>
internal sealed class ListChildJobsByNameQuery
{
    public readonly long ParentJobId;
    public readonly IReadOnlyList<string> Names;

    public ListChildJobsByNameQuery(long ParentJobId, IReadOnlyList<string> Names)
    {
        this.ParentJobId = ParentJobId;
        this.Names = Names;
    }
}
