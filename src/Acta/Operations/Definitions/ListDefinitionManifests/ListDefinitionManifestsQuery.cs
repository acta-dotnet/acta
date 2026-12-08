using System.Data.Common;

namespace Acta;

/// <summary>The named definitions of one namespace whose manifests to read, inside <see cref="Transaction"/> when a deploy owns one.</summary>
internal sealed class ListDefinitionManifestsQuery
{
    public readonly int NamespaceId;
    public readonly IReadOnlyList<string> DefinitionNames;
    public readonly DbTransaction? Transaction;

    public ListDefinitionManifestsQuery(int NamespaceId, IReadOnlyList<string> DefinitionNames, DbTransaction? Transaction = null)
    {
        this.NamespaceId = NamespaceId;
        this.DefinitionNames = DefinitionNames;
        this.Transaction = Transaction;
    }
}
