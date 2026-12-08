namespace Acta;

/// <summary>The job whose step result to read, and the step's name as the caller spelled it.</summary>
internal sealed class GetJobStepResultOrDefaultQuery
{
    public readonly JobLookup Job;
    public readonly string Name;

    public GetJobStepResultOrDefaultQuery(JobLookup Job, string Name)
    {
        this.Job = Job;
        this.Name = Name;
    }
}
