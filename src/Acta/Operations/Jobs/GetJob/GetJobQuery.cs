namespace Acta;

/// <summary>The job to read.</summary>
internal sealed class GetJobQuery
{
    public readonly JobLookup Job;

    public GetJobQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
