namespace Acta;

/// <summary>The scheduled definition whose permanent slot is wanted, by its path.</summary>
internal sealed class GetJobIdBySlotQuery
{
    public readonly string JobNamespace;
    public readonly string JobName;

    public GetJobIdBySlotQuery(string JobNamespace, string JobName)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
