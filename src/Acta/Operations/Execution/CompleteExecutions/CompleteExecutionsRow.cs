namespace Acta;

/// <summary>
/// One completion's answer, keyed by its job and execution number. <c>Action</c> says whether the batch completed the
/// attempt, lost ownership, or found the job terminal or moved past this execution. <c>FinalJobStatusCode</c> and
/// <c>FinalNextRunAtUtc</c> are the row after the call (null when the row is gone), compared against <c>DbNowUtc</c> with
/// no host-clock assumption; <c>ParentReleased</c> means a terminal landing flipped a Suspended parent to Ready, waking
/// every worker namespace since the parent may live elsewhere, and <c>LanePromoted</c> that the lane's next member is now Ready.
/// </summary>
[DbProjection]
internal sealed class CompleteExecutionsRow
{
    public readonly long JobId;
    public readonly long ExecutionNumber;
    public readonly CompleteExecutionsAction Action;
    public readonly byte? FinalJobStatusCode;
    public readonly DateTime? FinalNextRunAtUtc;
    public readonly DateTime DbNowUtc;
    public readonly bool ParentReleased;
    public readonly bool LanePromoted;

    public CompleteExecutionsRow(
        long JobId,
        long ExecutionNumber,
        CompleteExecutionsAction Action,
        byte? FinalJobStatusCode,
        DateTime? FinalNextRunAtUtc,
        DateTime DbNowUtc,
        bool ParentReleased,
        bool LanePromoted
    )
    {
        this.JobId = JobId;
        this.ExecutionNumber = ExecutionNumber;
        this.Action = Action;
        this.FinalJobStatusCode = FinalJobStatusCode;
        this.FinalNextRunAtUtc = FinalNextRunAtUtc;
        this.DbNowUtc = DbNowUtc;
        this.ParentReleased = ParentReleased;
        this.LanePromoted = LanePromoted;
    }

    /// <summary>True when the row after the call is Cancelled.</summary>
    public bool IsCancelled => FinalJobStatusCode == (byte)JobStatusCode.Cancelled;
}
