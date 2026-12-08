namespace Acta;

/// <summary>One generate-phase read: the namespace, the cursor, the batch size, and the horizon.</summary>
internal sealed class ListAlertableEventsQuery
{
    public readonly int NamespaceId;
    public readonly AlertsCursor Cursor;
    public readonly int BatchSize;
    public readonly DateTime HorizonUtc;

    public ListAlertableEventsQuery(int NamespaceId, AlertsCursor Cursor, int BatchSize, DateTime HorizonUtc)
    {
        this.NamespaceId = NamespaceId;
        this.Cursor = Cursor;
        this.BatchSize = BatchSize;
        this.HorizonUtc = HorizonUtc;
    }
}
