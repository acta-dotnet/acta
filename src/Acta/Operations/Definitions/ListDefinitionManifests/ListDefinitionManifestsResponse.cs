namespace Acta;

/// <summary>The stored manifest of each named definition, by name; a name with no stored definition is absent.</summary>
internal sealed class ListDefinitionManifestsResponse
{
    public IReadOnlyDictionary<string, string> Manifests { get; init; }

    public ListDefinitionManifestsResponse(IReadOnlyDictionary<string, string> Manifests)
    {
        this.Manifests = Manifests;
    }
}
