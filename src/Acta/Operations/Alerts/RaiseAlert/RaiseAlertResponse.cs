namespace Acta;

/// <summary>
/// One alert raise's outcome: the row's post-raise <c>occurrence_count</c> and
/// <c>last_projected_execution_number</c>, and its <c>alert_ref</c>: the row the raise opened, or the open row a repeated
/// key collapsed onto. When the raise applied, the mark equals the command's <c>SourceExecutionNumber</c> by definition;
/// when the replay guard held the write back, all three are the stored ones - which is how the projector tells the true
/// threshold-crossing event (the mark still names it) apart from a replayed neighbour whose raise the row had already
/// absorbed.
/// </summary>
internal sealed class RaiseAlertResponse
{
    public readonly int OccurrenceCount;
    public readonly long? LastProjectedExecutionNumber;
    public readonly Guid AlertRef;

    public RaiseAlertResponse(int OccurrenceCount, long? LastProjectedExecutionNumber, Guid AlertRef)
    {
        this.OccurrenceCount = OccurrenceCount;
        this.LastProjectedExecutionNumber = LastProjectedExecutionNumber;
        this.AlertRef = AlertRef;
    }
}
