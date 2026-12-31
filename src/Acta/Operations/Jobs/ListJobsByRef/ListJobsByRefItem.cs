namespace Acta;

/// <summary>One job found by its ref, with the namespace and definition it runs under.</summary>
[DbProjection(ByName = true)]
internal sealed class ListJobsByRefItem
{
    public readonly Guid JobRef;
    public readonly long JobId;
    public readonly long? ParentJobId;
    public readonly string JobNamespace;
    public readonly string JobName;

    public ListJobsByRefItem(Guid JobRef, string JobNamespace, string JobName, long JobId, long? ParentJobId)
    {
        this.JobRef = JobRef;
        this.JobId = JobId;
        this.ParentJobId = ParentJobId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
