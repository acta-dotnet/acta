using System.Data.Common;

namespace Acta;

/// <summary>The named definitions of one namespace whose manifests to read, inside <paramref name="Transaction"/> when a deploy owns one.</summary>
internal sealed record ListDefinitionManifestsQuery(
    int NamespaceId,
    IReadOnlyList<string> DefinitionNames,
    DbTransaction? Transaction = null
);
