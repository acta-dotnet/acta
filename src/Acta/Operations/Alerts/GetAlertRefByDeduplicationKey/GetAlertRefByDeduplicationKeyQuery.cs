namespace Acta;

/// <summary>The open alert to find by its deduplication key within a namespace, the key already canonical.</summary>
internal sealed class GetAlertRefByDeduplicationKeyQuery
{
    public readonly int NamespaceId;
    public readonly string DeduplicationKey;

    public GetAlertRefByDeduplicationKeyQuery(int NamespaceId, string DeduplicationKey)
    {
        this.NamespaceId = NamespaceId;
        this.DeduplicationKey = DeduplicationKey;
    }
}
