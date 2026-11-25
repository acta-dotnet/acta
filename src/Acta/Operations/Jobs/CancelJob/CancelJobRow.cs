namespace Acta;

/// <summary>
/// The cancel routine's row: the outcome, the parent and the job's own ref, which name the child latch the caller raises
/// after the cancel commits, and whether the cancel promoted the next member of the job's lane.
/// </summary>
[DbProjection]
internal sealed record CancelJobRow(
    ControlAction Action,
    JobStatusCode? Status,
    long? ParentJobId,
    Guid? JobRef,
    long? Version,
    bool LanePromoted
);
