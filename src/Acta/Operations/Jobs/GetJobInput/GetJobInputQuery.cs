namespace Acta;

/// <summary>The job whose stored input to read.</summary>
internal sealed class GetJobInputQuery
{
    public readonly JobLookup Job;

    public GetJobInputQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
