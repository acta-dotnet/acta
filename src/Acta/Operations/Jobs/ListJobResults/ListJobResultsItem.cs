namespace Acta;

/// <summary>One job's stored result with the job's namespace and name, which a typed read checks the result type against.</summary>
[DbProjection]
internal sealed class ListJobResultsItem
{
    public readonly long JobId;
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly byte FormatId;
    public readonly ReadOnlyMemory<byte> Data;

    public ListJobResultsItem(long JobId, string JobNamespace, string JobName, byte FormatId, ReadOnlyMemory<byte> Data)
    {
        this.JobId = JobId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.FormatId = FormatId;
        this.Data = Data;
    }
}
