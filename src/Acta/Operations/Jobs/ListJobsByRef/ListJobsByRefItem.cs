namespace Acta;

/// <summary>One job found by its ref, with the namespace and definition it runs under.</summary>
[DbProjection(ByName = true)]
internal sealed class ListJobsByRefItem
{
    public readonly Guid JobRef;
    public readonly string JobNamespace;
    public readonly string JobName;

    public ListJobsByRefItem(Guid JobRef, string JobNamespace, string JobName)
    {
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
