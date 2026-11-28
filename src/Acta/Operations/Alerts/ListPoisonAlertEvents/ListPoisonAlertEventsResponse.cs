namespace Acta;

/// <summary>The skipped events still in the event history, in (created_at_utc, execution_number, event_id) order.</summary>
internal sealed record ListPoisonAlertEventsResponse(IReadOnlyList<AlertableEvent> Events);
