namespace Acta;

/// <summary>The definition whose catalog id to find, by its natural key.</summary>
internal sealed class GetDefinitionIdQuery
{
    public readonly string JobNamespace;
    public readonly string JobName;

    public GetDefinitionIdQuery(string JobNamespace, string JobName)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
