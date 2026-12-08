using System.Data.Common;

namespace Acta;

/// <summary>The namespace whose whole catalog to read, inside <see cref="Transaction"/> when a deploy owns one.</summary>
internal sealed class ListDefinitionContractsQuery
{
    public readonly int NamespaceId;
    public readonly DbTransaction? Transaction;

    public ListDefinitionContractsQuery(int NamespaceId, DbTransaction? Transaction = null)
    {
        this.NamespaceId = NamespaceId;
        this.Transaction = Transaction;
    }
}
