namespace Acta;

/// <summary>The job whose status to read.</summary>
internal sealed class GetJobStatusQuery
{
    public readonly JobLookup Job;

    public GetJobStatusQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
