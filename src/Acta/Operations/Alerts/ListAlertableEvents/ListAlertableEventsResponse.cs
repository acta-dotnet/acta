namespace Acta;

/// <summary>The next alertable events past the cursor, in (created_at_utc, execution_number, id) order.</summary>
internal sealed record ListAlertableEventsResponse(IReadOnlyList<AlertableEvent> Events);
