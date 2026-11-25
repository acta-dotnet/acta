namespace Acta;

/// <summary>
/// The row a trigger answers: the action plus the schedule row's state after the attempt and the slot's ref when applied,
/// one <c>(action, status, paused_until_utc, next_occurrence_at_utc, version, job_ref)</c> row bound by position.
/// </summary>
[DbProjection]
internal sealed record TriggerScheduleRow(
    ControlAction Action,
    ScheduleStatusCode? Status,
    DateTime? PausedUntilUtc,
    DateTime? NextOccurrenceAtUtc,
    long? Version,
    JobRef? JobRef
);
