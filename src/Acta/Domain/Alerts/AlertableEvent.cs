namespace Acta;

/// <summary>
/// One alert-relevant <c>events</c> row for the <c>sys.alerts</c> generate phase, joined to its definition's alert
/// policy and classified from its immutable code and details' <c>reason</c>, never from <c>jobs_state</c>, so
/// projection is a pure function of the event stream. The stamp, then <see cref="ExecutionNumber"/>, the attempt the
/// event ended and what an alert's mark records, then the id position the cursor and skips, since ids promise no order.
/// <see cref="JobRef"/> is null once retention has removed the job and kept the event. <see cref="Superseded"/> marks a
/// replayed skip a later attempt's success of its job already answered.
/// </summary>
[DbProjection(ByName = true)]
internal sealed record AlertableEvent(
    long EventId,
    DateTime CreatedAtUtc,
    long JobId,
    Guid? JobRef,
    string JobName,
    AlertProfileCode AlertProfile,
    string? AlertChannelName,
    EventCode EventCode,
    long ExecutionNumber,
    string? EventMessage,
    byte DetailsFormatId,
    byte[]? Details,
    bool Superseded
)
{
    /// <summary>The <see cref="EventReason"/> kebab from the details payload, or null when it records none.</summary>
    public string? Reason() => EventDetails.Read(DetailsFormatId, Details, "reason");
}
