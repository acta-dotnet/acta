namespace Acta;

/// <summary>The definition to read, by its natural key.</summary>
internal sealed class GetDefinitionQuery
{
    public readonly string JobNamespace;
    public readonly string JobName;

    public GetDefinitionQuery(string JobNamespace, string JobName)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
