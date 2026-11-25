namespace Acta;

/// <summary>One stored definition's name and manifest.</summary>
[DbProjection(ByName = true)]
internal readonly record struct ListDefinitionManifestsRow(string DefinitionName, string Manifest);
