namespace Acta;

/// <summary>The public ref to resolve.</summary>
internal sealed class GetJobIdByRefQuery
{
    public readonly JobRef JobRef;

    public GetJobIdByRefQuery(JobRef JobRef)
    {
        this.JobRef = JobRef;
    }
}
