namespace Acta;

/// <summary>The ids of a job's direct children, terminal ones included.</summary>
internal sealed class ListChildJobIdsResponse
{
    public IReadOnlyList<long> ChildJobIds { get; init; }

    public ListChildJobIdsResponse(IReadOnlyList<long> ChildJobIds)
    {
        this.ChildJobIds = ChildJobIds;
    }
}
