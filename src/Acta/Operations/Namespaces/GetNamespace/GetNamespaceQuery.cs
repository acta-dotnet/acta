namespace Acta;

/// <summary>One namespace by its name.</summary>
internal sealed class GetNamespaceQuery
{
    public readonly string NamespaceName;

    public GetNamespaceQuery(string NamespaceName)
    {
        this.NamespaceName = NamespaceName;
    }
}
