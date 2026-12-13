namespace Acta;

/// <summary>
/// One deliver-phase read: the namespace, how many due alerts to take, the cursor the projector reached, and the alert
/// the page before this one ended on, null for the first page.
/// </summary>
internal sealed class ListDeliverableAlertsQuery
{
    public readonly int NamespaceId;
    public readonly int BatchSize;
    public readonly AlertsCursor Cursor;
    public readonly DeliverableAlert? After;

    public ListDeliverableAlertsQuery(int NamespaceId, int BatchSize, AlertsCursor Cursor, DeliverableAlert? After)
    {
        this.NamespaceId = NamespaceId;
        this.BatchSize = BatchSize;
        this.Cursor = Cursor;
        this.After = After;
    }
}
