namespace Acta;

/// <summary>The job whose latest stored result to read.</summary>
internal sealed class GetJobResultQuery
{
    public readonly JobLookup Job;

    public GetJobResultQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
