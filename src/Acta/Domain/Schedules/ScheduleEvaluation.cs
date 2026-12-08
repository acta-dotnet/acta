namespace Acta;

/// <summary>
/// One evaluation's outcome, the whole of what the admitter writes for a schedule: the one nominal occurrence admitted
/// (null when none), the audited range the misfire policy skipped, the range that aged past the expiry, the new cursor
/// fields, whether an elapsed timed pause is over, whether the schedule now pauses for an operator, under
/// <see cref="ScheduleEvaluationStatusCode.Failing"/> what the source said, and whether the skipped range is an
/// occurrence the source no longer produces. Two decisions with the same cursor fields, status, and nothing decided
/// are the same, which is how a pass tells a no-op from a write.
/// </summary>
internal sealed class ScheduleEvaluation
{
    public readonly AdmittedOccurrence? Admit;
    public readonly DateTime? SkippedFromUtc;
    public readonly DateTime? SkippedThroughUtc;
    public readonly DateTime? ExpiredFromUtc;
    public readonly DateTime? ExpiredThroughUtc;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly DateTime? NextEvaluationAtUtc;
    public readonly ScheduleEvaluationStatusCode Status;
    public readonly bool PauseEnded;
    public readonly bool PausedByExpiry;
    public readonly string? Error;
    public readonly bool SourceChanged;

    public ScheduleEvaluation(
        AdmittedOccurrence? Admit,
        DateTime? SkippedFromUtc,
        DateTime? SkippedThroughUtc,
        DateTime? ExpiredFromUtc,
        DateTime? ExpiredThroughUtc,
        DateTime? NextOccurrenceAtUtc,
        DateTime? NextEvaluationAtUtc,
        ScheduleEvaluationStatusCode Status,
        bool PauseEnded,
        bool PausedByExpiry,
        string? Error = null,
        bool SourceChanged = false
    )
    {
        this.Admit = Admit;
        this.SkippedFromUtc = SkippedFromUtc;
        this.SkippedThroughUtc = SkippedThroughUtc;
        this.ExpiredFromUtc = ExpiredFromUtc;
        this.ExpiredThroughUtc = ExpiredThroughUtc;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.NextEvaluationAtUtc = NextEvaluationAtUtc;
        this.Status = Status;
        this.PauseEnded = PauseEnded;
        this.PausedByExpiry = PausedByExpiry;
        this.Error = Error;
        this.SourceChanged = SourceChanged;
    }

    /// <summary>Whether the evaluation changes anything the row holds, against the cursor it was made from.</summary>
    public bool Changes(ScheduleCursor cursor, DateTime? nextEvaluationAtUtc) =>
        Admit is not null
        || PauseEnded
        || PausedByExpiry
        || ExpiredFromUtc is not null
        || NextOccurrenceAtUtc != cursor.NextOccurrenceAtUtc
        || Status != cursor.EvaluationStatus
        || NextEvaluationAtUtc != nextEvaluationAtUtc;
}

/// <summary>
/// The nominal occurrence an evaluation admitted, and, under a coalescing policy, the last due occurrence it stands
/// for: every occurrence in (<see cref="OccurrenceAtUtc"/>, <see cref="CoveredThroughUtc"/>] was decided by this one
/// firing. Equal when the firing stands for itself alone.
/// </summary>
internal sealed record AdmittedOccurrence(DateTime OccurrenceAtUtc, DateTime CoveredThroughUtc);
