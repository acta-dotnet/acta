namespace Acta;

/// <summary>The refs to find the jobs of.</summary>
internal sealed class ListJobsByRefQuery
{
    public readonly IReadOnlyList<Guid> JobRefs;

    public ListJobsByRefQuery(IReadOnlyList<Guid> JobRefs)
    {
        this.JobRefs = JobRefs;
    }
}
