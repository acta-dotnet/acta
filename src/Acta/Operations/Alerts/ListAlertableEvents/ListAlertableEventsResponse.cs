namespace Acta;

/// <summary>The next alertable events past the cursor, in (created_at_utc, execution_number, id) order.</summary>
internal sealed class ListAlertableEventsResponse
{
    public IReadOnlyList<AlertableEvent> Events { get; init; }

    public ListAlertableEventsResponse(IReadOnlyList<AlertableEvent> Events)
    {
        this.Events = Events;
    }
}
