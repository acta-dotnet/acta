namespace Acta;

/// <summary>The parent whose direct children to list.</summary>
internal sealed class ListChildJobIdsQuery
{
    public readonly long ParentJobId;

    public ListChildJobIdsQuery(long ParentJobId)
    {
        this.ParentJobId = ParentJobId;
    }
}
