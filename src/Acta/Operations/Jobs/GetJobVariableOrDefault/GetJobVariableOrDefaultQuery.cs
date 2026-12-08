namespace Acta;

/// <summary>The job whose variable to read, and the variable's name as the caller spelled it.</summary>
internal sealed class GetJobVariableOrDefaultQuery
{
    public readonly JobLookup Job;
    public readonly string Name;

    public GetJobVariableOrDefaultQuery(JobLookup Job, string Name)
    {
        this.Job = Job;
        this.Name = Name;
    }
}
