namespace Acta;

/// <summary>The job whose internal id to resolve.</summary>
internal sealed class GetJobIdQuery
{
    public readonly JobLookup Job;

    public GetJobIdQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
