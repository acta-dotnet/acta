namespace Acta;

/// <summary>One deliver-phase read: the namespace, how many due alerts to take, and the cursor the projector reached.</summary>
internal sealed class ListDeliverableAlertsQuery
{
    public readonly int NamespaceId;
    public readonly int BatchSize;
    public readonly AlertsCursor Cursor;

    public ListDeliverableAlertsQuery(int NamespaceId, int BatchSize, AlertsCursor Cursor)
    {
        this.NamespaceId = NamespaceId;
        this.BatchSize = BatchSize;
        this.Cursor = Cursor;
    }
}
