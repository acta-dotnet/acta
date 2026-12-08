namespace Acta;

/// <summary>The job whose lineage to map, and how many children to show.</summary>
internal sealed class GetJobLineageMapQuery
{
    public readonly JobLookup Job;
    public readonly GetJobLineageMapOptions? Options;

    public GetJobLineageMapQuery(JobLookup Job, GetJobLineageMapOptions? Options)
    {
        this.Job = Job;
        this.Options = Options;
    }
}
