namespace Acta;

/// <summary>The job to explain.</summary>
internal sealed class ExplainJobQuery
{
    public readonly JobLookup Job;

    public ExplainJobQuery(JobLookup Job)
    {
        this.Job = Job;
    }
}
