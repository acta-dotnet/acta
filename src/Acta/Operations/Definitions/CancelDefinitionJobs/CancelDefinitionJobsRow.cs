namespace Acta;

/// <summary>
/// One row of a pass's single result set: where the next pass reads on from and whether the pass promoted a lane member,
/// both repeated on every row, plus one cancelled job's id, its parent and its ref. <c>JobId</c> is null on the single row
/// a pass that cancelled nothing returns.
/// </summary>
[DbProjection(ByName = true)]
internal readonly record struct CancelDefinitionJobsRow(
    long? NextAfterJobId,
    long? JobId,
    long? ParentJobId,
    Guid? JobRef,
    bool LanePromoted
);
