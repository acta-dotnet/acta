namespace Acta;

/// <summary>The stored manifest of each named definition, by name; a name with no stored definition is absent.</summary>
internal sealed record ListDefinitionManifestsResponse(IReadOnlyDictionary<string, string> Manifests);
