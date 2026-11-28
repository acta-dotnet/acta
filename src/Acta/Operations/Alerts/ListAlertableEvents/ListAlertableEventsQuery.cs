namespace Acta;

/// <summary>One generate-phase read: the namespace, the cursor, the batch size, and the horizon.</summary>
internal sealed record ListAlertableEventsQuery(int NamespaceId, AlertsCursor Cursor, int BatchSize, DateTime HorizonUtc);
