namespace Acta;

/// <summary>The registered job whose input contract to read.</summary>
internal sealed class GetDefinitionInputTemplateQuery
{
    public readonly string JobNamespace;
    public readonly string JobName;

    public GetDefinitionInputTemplateQuery(string JobNamespace, string JobName)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
    }
}
