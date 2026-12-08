namespace Acta;

/// <summary>The namespace to scan for child latches a terminal child never set.</summary>
internal sealed class ListStaleJobChildLatchesQuery
{
    public readonly int NamespaceId;

    public ListStaleJobChildLatchesQuery(int NamespaceId)
    {
        this.NamespaceId = NamespaceId;
    }
}
